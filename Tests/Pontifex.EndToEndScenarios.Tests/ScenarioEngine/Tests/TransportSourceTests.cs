using System;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Harness;
using Pontifex.Factory.Compilation;
using Pontifex.Factory.Registration;
using Pontifex.TransportFormula;
using Scriba;

namespace Pontifex.EndToEndScenarios;

[TestFixture]
[Category("EndToEnd.ScenarioEngine")]
public sealed class TransportSourceTests
{
    private const string ServerFormula = "server-formula";
    private const string ClientFormula = "client-formula";

    [Test]
    public void Constructor_rejects_null_arguments()
    {
        var factory = CreateFactory();

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(
                () => _ = new TransportSource(
                    TransportType.RawReliable,
                    null!,
                    ServerFormula,
                    ClientFormula));
            Assert.Throws<ArgumentNullException>(
                () => _ = new TransportSource(
                    TransportType.RawReliable,
                    factory,
                    null!,
                    ClientFormula));
            Assert.Throws<ArgumentNullException>(
                () => _ = new TransportSource(
                    TransportType.RawReliable,
                    factory,
                    ServerFormula,
                    null!));
        });
    }

    [Test]
    public void Shared_memory_reaches_both_compilers()
    {
        var factory = CreateFactory();
        var source = new TransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula);
        source.BuildServer(MemoryRental.Shared, new Logger([]));
        source.BuildClient(MemoryRental.Shared, new Logger([]));

        Assert.Multiple(() =>
        {
            Assert.That(factory.Compilers, Has.Count.EqualTo(2));
            Assert.That(factory.Compilers[0].Memory, Is.SameAs(MemoryRental.Shared));
            Assert.That(factory.Compilers[1].Memory, Is.SameAs(MemoryRental.Shared));
        });
    }

    [Test]
    public void Source_uses_the_fixed_formulas_and_role_compilers()
    {
        var factory = CreateFactory();
        var source = new TransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula);
        ITransport server = source.BuildServer(MemoryRental.Shared, new Logger([]));
        ITransport client = source.BuildClient(MemoryRental.Shared, new Logger([]));

        Assert.Multiple(() =>
        {
            Assert.That(source.ServerFormula, Is.EqualTo(ServerFormula));
            Assert.That(source.ClientFormula, Is.EqualTo(ClientFormula));
            Assert.That(server.Type, Is.EqualTo(TransportType.RawReliable));
            Assert.That(client.Type, Is.EqualTo(TransportType.RawReliable));
            Assert.That(server.Name, Is.EqualTo(ServerFormula));
            Assert.That(client.Name, Is.EqualTo(ClientFormula));
            Assert.That(factory.Compilers[0].Role, Is.EqualTo(TransportRole.Server));
            Assert.That(factory.Compilers[1].Role, Is.EqualTo(TransportRole.Client));
        });
    }

    [Test]
    public void Every_build_call_compiles_a_fresh_transport()
    {
        var factory = CreateFactory();
        var source = new TransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula);
        ITransport first = source.BuildServer(MemoryRental.Shared, new Logger([]));
        ITransport second = source.BuildServer(MemoryRental.Shared, new Logger([]));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(factory.Transports, Has.Count.EqualTo(2));
            Assert.That(factory.Compilers, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void Expected_type_mismatch_throws_factory_exception_on_build()
    {
        var factory = new FakeTransportFactory()
            .Add(ServerFormula, TransportType.RRReliable)
            .Add(ClientFormula, TransportType.RRReliable);
        var source = new TransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula);
        Assert.Multiple(() =>
        {
            Assert.Throws<FactoryException>(
                () => source.BuildServer(MemoryRental.Shared, new Logger([])));
            Assert.Throws<FactoryException>(
                () => source.BuildClient(MemoryRental.Shared, new Logger([])));
        });
    }

    [Test]
    public void Shared_logger_identity_reaches_both_compilers()
    {
        var factory = CreateFactory();
        var source = new TransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula);
        var logger = new Logger([]);
        source.BuildServer(MemoryRental.Shared, logger);
        source.BuildClient(MemoryRental.Shared, logger);

        Assert.Multiple(() =>
        {
            Assert.That(factory.Compilers[0].Logger, Is.SameAs(logger));
            Assert.That(factory.Compilers[1].Logger, Is.SameAs(logger));
        });
    }

    private static FakeTransportFactory CreateFactory() =>
        new FakeTransportFactory()
            .Add(ServerFormula, TransportType.RawReliable)
            .Add(ClientFormula, TransportType.RawReliable);
}
