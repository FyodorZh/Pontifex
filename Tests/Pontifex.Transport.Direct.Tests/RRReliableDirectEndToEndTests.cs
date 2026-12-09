using Actuarius.Memory;
using Pontifex.EndToEndScenarios;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.Factory;
using Pontifex.RR.Reliable.Direct;
using Pontifex.TransportFormula.Registry;

namespace Pontifex.Tests;

/// <summary>
/// Real RRReliable Direct transport through the production engine and the
/// production Ping scenarios. Every run gets a fresh GUID formula pair, one shared
/// request/response echo server, and ten worker clients that recycle after the
/// case's configured completed-request limit.
/// </summary>
[TestFixture]
[Category("Direct.EndToEnd")]
[Category("Integration")]
public sealed class RRReliableDirectEndToEndTests
{
    private const int ConcurrentClients = 10;
    private const int MaxRequestsPerSession = 60_000;
    private static readonly TimeSpan RunDuration = TimeSpan.FromSeconds(10);

    private static readonly Lazy<ITransportFactory> SharedFactory = new(BuildFactory);

    [Test]
    public async Task All_normative_cases_run_with_ten_concurrent_clients()
    {
        foreach (IScenario scenario in Scenarios())
        {
            string formula = $"direct-rr-reliable(\"{Guid.NewGuid():N}\")";
            var source = new StaticTransportSource(
                TransportType.RRReliable,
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
            new PingRRReliableScenario(
                TimeSpan.FromSeconds(1),
                10,
                MaxRequestsPerSession,
                RunDuration),
            new PingRRReliableScenario(
                TimeSpan.FromSeconds(0.01),
                10,
                MaxRequestsPerSession,
                RunDuration),
            new PingRRReliableScenario(
                TimeSpan.FromSeconds(0.1),
                1024 * 1024,
                MaxRequestsPerSession,
                RunDuration)
        ];
    }

    private static ITransportFactory BuildFactory()
    {
        ITransportFactoryBuilder builder = TransportFactoryBootstrap.CreateBuilder();
        builder.Registry.RegisterType(
            new TransportTypeInfo(
                TransportType.RRReliable,
                nameof(TransportType.RRReliable)));
        builder.RegisterTransport(RRReliableDirectBinding.CreateRegistration());
        return builder.Build();
    }
}
