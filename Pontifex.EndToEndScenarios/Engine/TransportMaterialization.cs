using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Factory;
using Pontifex.Factory.Compilation;
using Pontifex.Factory.Registration;
using Pontifex.TransportFormula.Registry;
using TransportTypeSet = Pontifex.TransportFormula.Registry.TransportTypeSet;
using TransportTypeSetKind = Pontifex.TransportFormula.Registry.TransportTypeSetKind;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Materialized transport construction for one run. Every build compiles a
    /// fresh transport from the owning source's factory; disposal releases the
    /// transferred provider context exactly once.
    /// </summary>
    internal sealed class TransportMaterialization : ITransportMaterialization
    {
        private readonly ITransportFactory _factory;
        private readonly IMemoryRental _memory;
        private readonly TransportTypeSet _expected;
        private readonly IAsyncDisposable? _context;
        private int _disposed;

        public TransportMaterialization(
            TransportType type,
            TransportFormulaPair formulas,
            ITransportFactory factory,
            IAsyncDisposable? context,
            IMemoryRental memory)
        {
            Formulas = formulas;
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _context = context;
            _memory = memory ?? throw new ArgumentNullException(nameof(memory));
            _expected = new TransportTypeSet(TransportTypeSetKind.Exactly, new[] { type });
            Logger = new RecordingLogger();
        }

        public TransportFormulaPair Formulas { get; }

        public RecordingLogger Logger { get; }

        public IMemoryRental Memory => _memory;

        public ITransport BuildServer()
        {
            return Build(TransportRole.Server, Formulas.ServerFormula);
        }

        public ITransport BuildClient()
        {
            return Build(TransportRole.Client, Formulas.ClientFormula);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_context is not null)
            {
                await _context.DisposeAsync().ConfigureAwait(false);
            }
        }

        private ITransport Build(TransportRole role, string formula)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(TransportMaterialization));
            }

            var expected = _expected;
            ITransportCompiler compiler = _factory.CreateCompiler(role, Logger, _memory);
            return _factory.Compile(formula, compiler, expected);
        }
    }
}
