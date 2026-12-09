using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios
{
    public interface ITransportSource
    {
        TransportType Type { get; }

        Task<ITransportMaterialization> Build();
    }
}
