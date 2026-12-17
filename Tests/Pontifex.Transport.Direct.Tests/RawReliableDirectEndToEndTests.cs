using Pontifex.EndToEndScenarios;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.Factory;
using Pontifex.Raw.Reliable.Direct;
using Pontifex.TransportFormula.Registry;

namespace Pontifex.Tests;

/// <summary>
/// Real RawReliable Direct transport through the production engine and the
/// production Ping scenarios. Every scenario runs as its own NUnit test case and
/// gets a fresh GUID formula pair, one shared echo server, and ten worker clients
/// for the case's configured duration.
/// </summary>
[TestFixture]
[Category("Direct.EndToEnd")]
[Category("Integration")]
public sealed class RawReliableDirectEndToEndTests
{
    private const int ConcurrentClients = 10;
    private static readonly TimeSpan RunDuration = TimeSpan.FromSeconds(10);

    private static readonly Lazy<ITransportFactory> SharedFactory = new(BuildFactory);

    [TestCaseSource(nameof(Scenarios))]
    public async Task Scenario_completes_with_ten_concurrent_clients(IScenario scenario)
    {
        string formula = $"direct(\"{Guid.NewGuid():N}\")";
        var source = new TransportSource(
            TransportType.RawReliable,
            SharedFactory.Value,
            formula,
            formula);

        await new ScenarioRunner().RunAsync(
            source,
            scenario,
            ConcurrentClients);
    }

    private static IEnumerable<TestCaseData> Scenarios()
    {
        yield return new TestCaseData(new PingRawReliableScenario(10, RunDuration, 5))
            .SetName("Ping_with_10_byte_payload_completes_with_ten_concurrent_clients");
        yield return new TestCaseData(new PingRawReliableScenario(1024 * 1024, RunDuration, 5))
            .SetName("Ping_with_1MiB_payload_completes_with_ten_concurrent_clients");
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
