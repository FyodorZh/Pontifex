using System;
using Actuarius.Memory;

namespace Pontifex.EndToEndScenarios
{
    public interface ITransportMaterialization : IAsyncDisposable
    {
        TransportFormulaPair Formulas { get; }

        RecordingLogger Logger { get; }

        IMemoryRental Memory { get; }

        ITransport BuildServer();

        ITransport BuildClient();
    }
}
