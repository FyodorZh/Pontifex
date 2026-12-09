using Actuarius.Memory;
using Pontifex.EndToEndScenarios;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.Factory;
using Pontifex.Raw.Reliable.Direct;
using Pontifex.TransportFormula.Registry;

namespace Pontifex.Tests;

/// <summary>
/// Real RawReliable Direct transport through the production engine and the
/// production Ping scenarios. Every run gets a fresh GUID formula pair, one shared
/// echo server, and ten worker clients for the case's configured duration.
/// </summary>
[TestFixture]
[Category("Direct.EndToEnd")]
[Category("Integration")]
public sealed class RawReliableDirectEndToEndTests
{
    private const int ConcurrentClients = 10;
    private static readonly TimeSpan RunDuration = TimeSpan.FromSeconds(10);

    private static readonly Lazy<ITransportFactory> SharedFactory = new(BuildFactory);

    [Test]
    public async Task All_normative_cases_run_with_ten_concurrent_clients()
    {
        foreach (IScenario scenario in Scenarios())
        {
            string formula = $"direct(\"{Guid.NewGuid():N}\")";
            var source = new StaticTransportSource(
                TransportType.RawReliable,
                SharedFactory.Value,
                formula,
                formula,
                MemoryRental.Shared);

            await new ScenarioRunner().RunAsync(
                source,
                scenario,
                ConcurrentClients);
        }
    }

    private static IReadOnlyList<IScenario> Scenarios()
    {
        return
        [
            new PingRawReliableScenario(TimeSpan.FromSeconds(1), 10, RunDuration),
            new PingRawReliableScenario(TimeSpan.FromSeconds(0.01), 10, RunDuration),
            new PingRawReliableScenario(TimeSpan.FromSeconds(0.1), 1024 * 1024, RunDuration)
        ];
    }

    private static ITransportFactory BuildFactory()
    {
        ITransportFactoryBuilder builder = TransportFactoryBootstrap.CreateBuilder();
        builder.Registry.RegisterType(
            new TransportTypeInfo(
                TransportType.RawReliable,
                nameof(TransportType.RawReliable)));
        builder.RegisterTransport(RawReliableDirectBinding.CreateRegistration());
        return builder.Build();
    }
}
