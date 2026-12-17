using Actuarius.Memory;
using Scriba;

namespace Pontifex.EndToEndScenarios
{
    public interface ITransportSource
    {
        TransportType Type { get; }

        string ServerFormula { get; }

        string ClientFormula { get; }

        ITransport BuildServer(IMemoryRental memory, ILogger logger);

        ITransport BuildClient(IMemoryRental memory, ILogger logger);
    }
}
