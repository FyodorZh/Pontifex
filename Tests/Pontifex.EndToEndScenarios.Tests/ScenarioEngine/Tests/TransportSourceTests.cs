using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Harness;
using Pontifex.Factory.Compilation;
using Pontifex.Factory.Registration;
using Pontifex.TransportFormula;

namespace Pontifex.EndToEndScenarios;

[TestFixture]
[Category("EndToEnd.ScenarioEngine")]
public sealed class TransportSourceTests
{
    private const string ServerFormula = "server-formula";
    private const string ClientFormula = "client-formula";
    private static readonly TransportFormulaPair Formulas = new(ServerFormula, ClientFormula);

    [Test]
    public void Static_constructor_rejects_null_arguments()
    {
        Assert.Throws<ArgumentNullException>(
            () => _ = new StaticTransportSource(
                TransportType.RawReliable,
                null!,
                ServerFormula,
                ClientFormula,
                MemoryRental.Shared));
    }

    [Test]
    public void Dynamic_constructor_rejects_null_arguments()
    {
        var factory = CreateFactory();

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(
                () => _ = new DynamicTransportSource(
                    TransportType.RawReliable,
                    null!,
                    () => new TransportFormulaResult(Formulas, null),
                    MemoryRental.Shared));
            Assert.Throws<ArgumentNullException>(
                () => _ = new DynamicTransportSource(
                    TransportType.RawReliable,
                    factory,
                    null!,
                    MemoryRental.Shared));
        });
    }

    [Test]
    public async Task Shared_memory_is_visible_to_the_instance_and_both_compilers()
    {
        var factory = CreateFactory();
        var source = new StaticTransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula,
            MemoryRental.Shared);

        var instance = await source.Build();

        Assert.That(instance.Memory, Is.SameAs(MemoryRental.Shared));

        instance.BuildServer();
        instance.BuildClient();

        Assert.Multiple(() =>
        {
            Assert.That(factory.Compilers, Has.Count.EqualTo(2));
            Assert.That(factory.Compilers[0].Memory, Is.SameAs(MemoryRental.Shared));
            Assert.That(factory.Compilers[1].Memory, Is.SameAs(MemoryRental.Shared));
        });
    }

    [Test]
    public async Task Static_source_uses_the_fixed_formulas_and_role_compilers()
    {
        var factory = CreateFactory();
        var source = new StaticTransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula,
            MemoryRental.Shared);
        var instance = await source.Build();

        ITransport server = instance.BuildServer();
        ITransport client = instance.BuildClient();

        Assert.Multiple(() =>
        {
            Assert.That(instance.Formulas, Is.EqualTo(Formulas));
            Assert.That(server.Type, Is.EqualTo(TransportType.RawReliable));
            Assert.That(client.Type, Is.EqualTo(TransportType.RawReliable));
            Assert.That(server.Name, Is.EqualTo("server-formula"));
            Assert.That(client.Name, Is.EqualTo("client-formula"));
            Assert.That(factory.Compilers[0].Role, Is.EqualTo(TransportRole.Server));
            Assert.That(factory.Compilers[1].Role, Is.EqualTo(TransportRole.Client));
        });
    }

    [Test]
    public async Task Dynamic_source_calls_the_provider_for_every_instance()
    {
        var factory = CreateFactory();
        int calls = 0;
        var contexts = new FakeAsyncContext[3];
        var source = new DynamicTransportSource(
            TransportType.RawReliable,
            factory,
            () =>
            {
                int index = Interlocked.Increment(ref calls) - 1;
                var context = new FakeAsyncContext();
                contexts[index] = context;
                return new TransportFormulaResult(Formulas, context);
            },
            MemoryRental.Shared);

        var first = await source.Build();
        var second = await source.Build();
        var third = await source.Build();

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(3));
            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(second, Is.Not.SameAs(third));
            Assert.That(contexts[0], Is.Not.SameAs(contexts[1]));
            Assert.That(contexts[1], Is.Not.SameAs(contexts[2]));
        });
    }

    [Test]
    public async Task Every_build_call_compiles_a_fresh_transport()
    {
        var factory = CreateFactory();
        var source = new StaticTransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula,
            MemoryRental.Shared);
        var instance = await source.Build();

        ITransport first = instance.BuildServer();
        ITransport second = instance.BuildServer();

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(factory.Transports, Has.Count.EqualTo(2));
            Assert.That(factory.Compilers, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Expected_type_mismatch_throws_factory_exception()
    {
        var factory = new FakeTransportFactory()
            .Add("server-formula", TransportType.RRReliable)
            .Add("client-formula", TransportType.RRReliable);
        var source = new StaticTransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula,
            MemoryRental.Shared);

        Assert.That(
            async () => await source.Build(),
            Throws.TypeOf<FactoryException>());
    }

    [Test]
    public async Task Shared_logger_identity_is_visible_to_both_compilers_and_results()
    {
        var factory = CreateFactory();
        var source = new StaticTransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula,
            MemoryRental.Shared);
        var instance = await source.Build();

        instance.BuildServer();
        instance.BuildClient();
        instance.Logger.e("first");
        factory.Compilers[0].Logger.e("second");

        Assert.Multiple(() =>
        {
            Assert.That(factory.Compilers[0].Logger, Is.SameAs(instance.Logger));
            Assert.That(factory.Compilers[1].Logger, Is.SameAs(instance.Logger));
            Assert.That(instance.Logger.Errors, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Repeated_instance_disposal_disposes_the_context_once()
    {
        var factory = CreateFactory();
        var context = new FakeAsyncContext();
        var source = new DynamicTransportSource(
            TransportType.RawReliable,
            factory,
            () => new TransportFormulaResult(Formulas, context),
            MemoryRental.Shared);
        var instance = await source.Build();

        await instance.DisposeAsync();
        await instance.DisposeAsync();

        Assert.That(context.DisposeCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task Materialization_disposal_never_stops_built_transports()
    {
        var factory = CreateFactory();
        var source = new StaticTransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula,
            MemoryRental.Shared);
        var instance = await source.Build();
        var server = (FakeTransport)instance.BuildServer();
        var client = (FakeTransport)instance.BuildClient();

        await instance.DisposeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(server.StopCount, Is.Zero);
            Assert.That(client.StopCount, Is.Zero);
        });
    }

    [Test]
    public async Task Builds_after_disposal_throw_object_disposed()
    {
        var factory = CreateFactory();
        var source = new StaticTransportSource(
            TransportType.RawReliable,
            factory,
            ServerFormula,
            ClientFormula,
            MemoryRental.Shared);
        var instance = await source.Build();
        await instance.DisposeAsync();

        Assert.Multiple(() =>
        {
            Assert.Throws<ObjectDisposedException>(() => instance.BuildServer());
            Assert.Throws<ObjectDisposedException>(() => instance.BuildClient());
        });
    }

    [Test]
    public async Task Formula_resolution_failure_disposes_the_provider_context()
    {
        var factory = new FakeTransportFactory()
            .Add("server-formula", TransportType.RRReliable)
            .Add("client-formula", TransportType.RRReliable);
        var context = new FakeAsyncContext();
        var source = new DynamicTransportSource(
            TransportType.RawReliable,
            factory,
            () => new TransportFormulaResult(Formulas, context),
            MemoryRental.Shared);

        Assert.That(
            async () => await source.Build(),
            Throws.TypeOf<FactoryException>());
        Assert.That(context.DisposeCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task Successful_instance_disposal_disposes_the_provider_context_once()
    {
        var factory = CreateFactory();
        var context = new FakeAsyncContext();
        var source = new DynamicTransportSource(
            TransportType.RawReliable,
            factory,
            () => new TransportFormulaResult(Formulas, context),
            MemoryRental.Shared);
        var instance = await source.Build();

        Assert.That(context.DisposeCalls, Is.Zero);

        await instance.DisposeAsync();

        Assert.That(context.DisposeCalls, Is.EqualTo(1));
    }

    private static FakeTransportFactory CreateFactory() =>
        new FakeTransportFactory()
            .Add("server-formula", TransportType.RawReliable)
            .Add("client-formula", TransportType.RawReliable);
}
