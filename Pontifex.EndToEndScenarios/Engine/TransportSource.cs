using System;
using Actuarius.Memory;
using Pontifex.Factory;
using Pontifex.Factory.Compilation;
using Pontifex.Factory.Registration;
using Scriba;
using TransportTypeSet = Pontifex.TransportFormula.Registry.TransportTypeSet;
using TransportTypeSetKind = Pontifex.TransportFormula.Registry.TransportTypeSetKind;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Transport source over one fixed formula pair. Every build compiles a fresh
    /// transport from the factory against the supplied memory and logger.
    /// </summary>
    public sealed class TransportSource : ITransportSource
    {
        private readonly ITransportFactory _factory;
        private readonly TransportTypeSet _expected;

        public TransportSource(
            TransportType type,
            ITransportFactory factory,
            string serverFormula,
            string clientFormula)
        {
            Type = type;
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            if (serverFormula is null)
            {
                throw new ArgumentNullException(nameof(serverFormula));
            }

            if (clientFormula is null)
            {
                throw new ArgumentNullException(nameof(clientFormula));
            }

            ServerFormula = serverFormula;
            ClientFormula = clientFormula;
            _expected = new TransportTypeSet(TransportTypeSetKind.Exactly, new[] { type });
        }

        public TransportType Type { get; }

        public string ServerFormula { get; }

        public string ClientFormula { get; }

        public ITransport BuildServer(IMemoryRental memory, ILogger logger)
        {
            return Build(TransportRole.Server, ServerFormula, memory, logger);
        }

        public ITransport BuildClient(IMemoryRental memory, ILogger logger)
        {
            return Build(TransportRole.Client, ClientFormula, memory, logger);
        }

        private ITransport Build(
            TransportRole role,
            string formula,
            IMemoryRental memory,
            ILogger logger)
        {
            if (memory is null)
            {
                throw new ArgumentNullException(nameof(memory));
            }

            if (logger is null)
            {
                throw new ArgumentNullException(nameof(logger));
            }

            ITransportCompiler compiler = _factory.CreateCompiler(role, logger, memory);
            return _factory.Compile(formula, compiler, _expected);
        }
    }
}
