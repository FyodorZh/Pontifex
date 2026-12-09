using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Endpoints;
using Pontifex.Raw.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios;

[TestFixture]
[Category("EndToEnd.ScenarioEngine")]
public sealed class RawReliableTrackingServerHandlerFactoryTests
{
    [Test]
    public void Callbacks_are_forwarded_to_the_inner_handler()
    {
        var innerHandler = new RecordingHandler();
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() => innerHandler));
        IRawReliableServerHandler wrapper = factory.TryCreate(Remote())!;

        var endpoint = new StubEndpoint();
        wrapper.OnConnected(endpoint);
        wrapper.OnReceived(NewPayload());
        wrapper.OnDisconnected(new UserIntention("test", "disconnect"));
        wrapper.OnStopped(new UserIntention("test", "stop"));

        Assert.Multiple(() =>
        {
            Assert.That(innerHandler.Connected, Is.EqualTo(1));
            Assert.That(innerHandler.Received, Is.EqualTo(1));
            Assert.That(innerHandler.Disconnected, Is.EqualTo(1));
            Assert.That(innerHandler.Stopped, Is.EqualTo(1));
            Assert.That(innerHandler.Endpoint, Is.SameAs(endpoint));
        });
    }

    [Test]
    public async Task Two_sessions_get_distinct_wrappers_with_independent_stop_tracking()
    {
        var handlers = new List<RecordingHandler>();
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() =>
            {
                var handler = new RecordingHandler();
                handlers.Add(handler);
                return handler;
            }));
        var clock = new TestClock();

        IRawReliableServerHandler first = factory.TryCreate(Remote())!;
        IRawReliableServerHandler second = factory.TryCreate(Remote())!;
        Assert.That(first, Is.Not.SameAs(second));

        var wait = factory.WaitForAllStoppedAsync(
            clock,
            clock.AddDuration(clock.GetTimestamp(), TimeSpan.FromSeconds(10)));
        Assert.That(wait.IsCompleted, Is.False);

        first.OnStopped(new UserIntention("test", "first"));
        Assert.That(wait.IsCompleted, Is.False);

        second.OnStopped(new UserIntention("test", "second"));
        await wait;
    }

    [Test]
    public void Null_inner_results_pass_through()
    {
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() => null));

        Assert.That(factory.TryCreate(Remote()), Is.Null);
    }

    [Test]
    public async Task In_flight_creation_is_tracked_until_completion()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var innerHandler = new RecordingHandler();
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() =>
            {
                entered.TrySetResult(true);
                release.Task.GetAwaiter().GetResult();
                return innerHandler;
            }));
        var clock = new TestClock();
        Task<IRawReliableServerHandler?> creation = Task.Run(() => factory.TryCreate(Remote()));

        await entered.Task;
        var wait = factory.WaitForAllStoppedAsync(
            clock,
            clock.AddDuration(clock.GetTimestamp(), TimeSpan.FromSeconds(10)));
        Assert.That(wait.IsCompleted, Is.False,
            "an in-flight factory call must keep the wait incomplete");

        release.TrySetResult(true);
        IRawReliableServerHandler wrapper = (await creation)!;
        Assert.That(wait.IsCompleted, Is.False);

        wrapper.OnStopped(new UserIntention("test", "stop"));
        await wait;
    }

    [Test]
    public async Task Repeated_on_stopped_counts_once()
    {
        var innerHandler = new RecordingHandler();
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() => innerHandler));
        var clock = new TestClock();
        IRawReliableServerHandler wrapper = factory.TryCreate(Remote())!;

        wrapper.OnStopped(new UserIntention("test", "first"));
        wrapper.OnStopped(new UserIntention("test", "second"));

        await factory.WaitForAllStoppedAsync(
            clock,
            clock.AddDuration(
                clock.GetTimestamp(),
                TimeSpan.FromSeconds(10)));

        Assert.That(innerHandler.Stopped, Is.EqualTo(2));
    }

    [Test]
    public async Task Wait_times_out_at_the_injected_deadline()
    {
        var innerHandler = new RecordingHandler();
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() => innerHandler));
        var clock = new TestClock();
        factory.TryCreate(Remote());

        long deadline = clock.AddDuration(
            clock.GetTimestamp(),
            TimeSpan.FromSeconds(1));
        Task wait = factory.WaitForAllStoppedAsync(clock, deadline);
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));

        Exception failure = await CaptureFailureAsync(wait);
        Assert.That(failure, Is.TypeOf<TimeoutException>());
    }

    [Test]
    public async Task Throwing_inner_factory_clears_in_flight_state()
    {
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() => throw new InvalidOperationException("factory failed")));
        var clock = new TestClock();

        Exception failure = await CaptureFailureAsync(
            () => Task.FromResult(factory.TryCreate(Remote())));
        Assert.That(failure, Is.TypeOf<InvalidOperationException>());

        await factory.WaitForAllStoppedAsync(
            clock,
            clock.AddDuration(
                clock.GetTimestamp(),
                TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task Throwing_inner_on_stopped_still_records_terminal_completion()
    {
        var innerHandler = new ThrowingStopHandler();
        var factory = new RawReliableTrackingServerHandlerFactory(
            new FixedFactory(() => innerHandler));
        var clock = new TestClock();
        IRawReliableServerHandler wrapper = factory.TryCreate(Remote())!;

        Assert.That(
            () => wrapper.OnStopped(new UserIntention("test", "stop")),
            Throws.InvalidOperationException);
        Assert.That(
            () => wrapper.OnStopped(new UserIntention("test", "stop again")),
            Throws.InvalidOperationException);

        await factory.WaitForAllStoppedAsync(
            clock,
            clock.AddDuration(
                clock.GetTimestamp(),
                TimeSpan.FromSeconds(10)));

        Assert.That(innerHandler.Stopped, Is.EqualTo(2));
    }

    private static IEndPoint Remote() => new StringEndPoint("remote");

    private static UnionDataList NewPayload()
    {
        UnionDataList payload = MemoryRental.Shared.CollectablePool.Acquire<UnionDataList>();
        payload.PutLast(1);
        return payload;
    }

    private static async Task<Exception> CaptureFailureAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("Expected the operation to fail.");
        return null!;
    }

    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("Expected the operation to fail.");
        return null!;
    }

    private sealed class FixedFactory : IRawReliableServerHandlerFactory<IRawReliableServerHandler>
    {
        private readonly Func<IRawReliableServerHandler?> _factory;

        public FixedFactory(Func<IRawReliableServerHandler?> factory)
        {
            _factory = factory;
        }

        public IRawReliableServerHandler? TryCreate(IEndPoint remote) => _factory();
    }

    private sealed class RecordingHandler : IRawReliableServerHandler
    {
        public IRawReliableEndpoint? Endpoint { get; private set; }

        public int Connected { get; private set; }

        public int Received { get; private set; }

        public int Disconnected { get; private set; }

        public int Stopped { get; private set; }

        public void OnConnected(IRawReliableEndpoint endPoint)
        {
            Endpoint = endPoint;
            Connected++;
        }

        public void OnReceived(UnionDataList receivedBuffer)
        {
            Received++;
            receivedBuffer.Release();
        }

        public void OnDisconnected(StopReason reason)
        {
            Disconnected++;
        }

        public void OnStopped(StopReason reason)
        {
            Stopped++;
        }
    }

    private sealed class ThrowingStopHandler : IRawReliableServerHandler
    {
        public int Stopped { get; private set; }

        public void OnConnected(IRawReliableEndpoint endPoint)
        {
        }

        public void OnReceived(UnionDataList receivedBuffer)
        {
            receivedBuffer.Release();
        }

        public void OnDisconnected(StopReason reason)
        {
        }

        public void OnStopped(StopReason reason)
        {
            Stopped++;
            throw new InvalidOperationException("inner stop failed");
        }
    }

    private sealed class StubEndpoint : IRawReliableEndpoint
    {
        public IEndPoint? RemoteEndPoint => null;

        public int MessageMaxByteSize => 1024;

        public bool IsConnected => true;

        public SendResult Send(UnionDataList bufferToSend)
        {
            bufferToSend.Release();
            return SendResult.Ok;
        }

        public bool Disconnect(StopReason reason) => true;

        public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
        {
        }
    }
}
