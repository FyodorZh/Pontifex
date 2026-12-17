using Pontifex.Utils;

namespace Pontifex.Tests;

/// <summary>
/// Pins the deadline arithmetic and bounded-wait contract of <see cref="ScenarioClock"/> and
/// <see cref="IScenarioClock"/>.
/// </summary>
[TestFixture]
public sealed class ScenarioClockTests
{
    private const long MillisecondFrequency = 1000;

    [Test]
    public void Now_ReportsTheUnderlyingTimestamp()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);

        provider.Advance(TimeSpan.FromTicks(1234));

        Assert.That(clock.Now.Timestamp, Is.EqualTo(1234));
    }

    [Test]
    public void After_ConvertsTheDurationToTimestampUnits()
    {
        var clock = new ScenarioClock(new FixedFrequencyTimeProvider(MillisecondFrequency));

        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1.5));

        Assert.That(deadline.Timestamp, Is.EqualTo(1500));
    }

    [Test]
    public void After_RoundsAFractionalUnitUp()
    {
        var clock = new ScenarioClock(new FixedFrequencyTimeProvider(MillisecondFrequency));

        Deadline deadline = clock.After(clock.Now, TimeSpan.FromTicks(1));

        Assert.That(deadline.Timestamp, Is.EqualTo(1));
    }

    [Test]
    public void After_WithZeroDuration_ReturnsTheSameTimestamp()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        provider.Advance(TimeSpan.FromTicks(42));

        Deadline deadline = clock.After(clock.Now, TimeSpan.Zero);

        Assert.That(deadline.Timestamp, Is.EqualTo(42));
    }

    [Test]
    public void After_WithNegativeDuration_Throws()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.Throws<ArgumentOutOfRangeException>(
            () => clock.After(clock.Now, TimeSpan.FromTicks(-1)));
    }

    [Test]
    public void After_WhenTheResultOverflows_Throws()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.Throws<OverflowException>(
            () => clock.After(new Deadline(long.MaxValue - 1), TimeSpan.FromSeconds(1)));
    }

    [Test]
    public void After_WhenTheScaledUnitsOverflow_Throws()
    {
        var clock = new ScenarioClock(new FixedFrequencyTimeProvider(long.MaxValue));

        Assert.Throws<OverflowException>(
            () => clock.After(new Deadline(1), TimeSpan.FromSeconds(1)));
    }

    [Test]
    public void Remaining_WithAFutureDeadline_ReturnsTheRemainingTime()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.That(
            clock.Remaining(new Deadline(TimeSpan.FromSeconds(1.5).Ticks)),
            Is.EqualTo(TimeSpan.FromSeconds(1.5)));
    }

    [Test]
    public void Remaining_RoundsAFractionalTickUp()
    {
        var clock = new ScenarioClock(new FixedFrequencyTimeProvider(7));

        Assert.That(clock.Remaining(new Deadline(1)), Is.EqualTo(TimeSpan.FromTicks(1428572)));
    }

    [Test]
    public void Remaining_WithAReachedDeadline_ReturnsZero()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        provider.Advance(TimeSpan.FromTicks(10));

        Assert.That(clock.Remaining(new Deadline(10)), Is.EqualTo(TimeSpan.Zero));
        Assert.That(clock.Remaining(new Deadline(5)), Is.EqualTo(TimeSpan.Zero));
    }

    [Test]
    public void Remaining_WhenTheDeltaExceedsTimeSpanRange_ReturnsMaxValue()
    {
        var clock = new ScenarioClock(new FixedFrequencyTimeProvider(1));

        Assert.That(clock.Remaining(new Deadline(long.MaxValue)), Is.EqualTo(TimeSpan.MaxValue));
    }

    [Test]
    public void Elapsed_ReturnsTheTimeBetweenTwoDeadlines()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.That(
            clock.Elapsed(new Deadline(0), new Deadline(TimeSpan.FromSeconds(1.4).Ticks)),
            Is.EqualTo(TimeSpan.FromSeconds(1.4)));
    }

    [Test]
    public void Elapsed_WhenTheDeltaExceedsTimeSpanRange_ReturnsMaxValue()
    {
        var clock = new ScenarioClock(new FixedFrequencyTimeProvider(1));

        Assert.That(
            clock.Elapsed(new Deadline(0), new Deadline(long.MaxValue)),
            Is.EqualTo(TimeSpan.MaxValue));
    }

    [Test]
    public void Elapsed_WithAReversedRange_ReturnsZero()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.That(clock.Elapsed(new Deadline(100), new Deadline(100)), Is.EqualTo(TimeSpan.Zero));
        Assert.That(clock.Elapsed(new Deadline(100), new Deadline(50)), Is.EqualTo(TimeSpan.Zero));
    }

    [Test]
    public async Task TryDelayAsync_WhenTheDelayElapses_ReturnsTrue()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);

        Task<bool> delay = clock.TryDelayAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.That(delay.IsCompleted, Is.False);

        provider.Advance(TimeSpan.FromSeconds(5));

        Assert.That(await delay, Is.True);
    }

    [Test]
    public async Task TryDelayAsync_WhenTheTokenIsCanceled_ReturnsFalse()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());
        using var cancellation = new CancellationTokenSource();

        Task<bool> delay = clock.TryDelayAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        cancellation.Cancel();

        Assert.That(await delay, Is.False);
    }

    [Test]
    public async Task TryDelayAsync_WithAnAlreadyCanceledToken_ReturnsFalse()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.That(await clock.TryDelayAsync(TimeSpan.FromSeconds(5), cancellation.Token), Is.False);
    }

    [Test]
    public async Task TryDelayAsync_WithZeroDelay_CompletesImmediately()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.That(await clock.TryDelayAsync(TimeSpan.Zero, CancellationToken.None), Is.True);
    }

    [Test]
    public void TryDelayAsync_WithInfiniteDelay_Throws()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.Throws<ArgumentOutOfRangeException>(
            () => clock.TryDelayAsync(Timeout.InfiniteTimeSpan, CancellationToken.None));
    }

    [Test]
    public async Task WaitAsync_WhenTheTaskCompletes_Completes()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var completion = new TaskCompletionSource<bool>();

        Task wait = clock.WaitAsync(completion.Task, deadline);
        completion.SetResult(true);

        await wait;
    }

    [Test]
    public void WaitAsync_WhenTheDeadlineIsReached_ThrowsTimeout()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;

        Task wait = clock.WaitAsync(never, deadline);
        provider.Advance(TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<TimeoutException>(async () => await wait);
    }

    [Test]
    public void WaitAsync_WithAnExpiredDeadline_ThrowsTimeout()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        provider.Advance(TimeSpan.FromSeconds(1));

        Task wait = clock.WaitAsync(never, deadline);

        Assert.ThrowsAsync<TimeoutException>(async () => await wait);
    }

    [Test]
    public void WaitAsync_WhenTheTokenIsCanceled_ThrowsOperationCanceled()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();

        Task wait = clock.WaitAsync(never, deadline, cancellation.Token);
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(async () => await wait);
    }

    [Test]
    public void WaitAsync_WhenTheTaskFaults_PropagatesTheFailure()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        Task faulted = Task.FromException(new InvalidOperationException("task"));

        Assert.ThrowsAsync<InvalidOperationException>(
            async () => await clock.WaitAsync(faulted, deadline));
    }

    [Test]
    public void WaitAsync_WithNullTask_Throws()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());

        Assert.Throws<ArgumentNullException>(
            () => clock.WaitAsync(null!, clock.After(clock.Now, TimeSpan.FromSeconds(1))));
    }

    [Test]
    public async Task RunBoundedAsync_ReturnsTheBodyResult()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));

        int result = await clock.RunBoundedAsync(_ => Task.FromResult(42), deadline);

        Assert.That(result, Is.EqualTo(42));
    }

    [Test]
    public async Task RunBoundedAsync_PassesTheDeadlineToTheBody()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        Deadline? captured = null;

        await clock.RunBoundedAsync(
            actual =>
            {
                captured = actual;
                return Task.FromResult(true);
            },
            deadline);

        Assert.That(captured.HasValue, Is.True);
        Assert.That(captured!.Value, Is.EqualTo(deadline));
    }

    [Test]
    public void RunBoundedAsync_WhenTheDeadlineIsReached_ThrowsTimeout()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;

        Task<bool> run = clock.RunBoundedAsync(_ => never, deadline);
        provider.Advance(TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<TimeoutException>(async () => await run);
    }

    [Test]
    public void RunBoundedAsync_WithAnExpiredDeadline_ThrowsTimeout()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        provider.Advance(TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<TimeoutException>(
            async () => await clock.RunBoundedAsync(_ => never, deadline));
    }

    [Test]
    public async Task RunBoundedAsync_WithAnExpiredDeadlineAndACompletedBody_ReturnsTheResult()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        provider.Advance(TimeSpan.FromSeconds(1));

        Assert.That(await clock.RunBoundedAsync(_ => Task.FromResult(7), deadline), Is.EqualTo(7));
    }

    [Test]
    public void RunBoundedAsync_WhenTheTokenIsCanceled_ThrowsOperationCanceled()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();

        Task<bool> run = clock.RunBoundedAsync(_ => never, deadline, cancellation.Token);
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(async () => await run);
    }

    [Test]
    public void RunBoundedAsync_WhenTheBodyThrows_PropagatesTheFailure()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<InvalidOperationException>(
            async () => await clock.RunBoundedAsync<bool>(
                _ => throw new InvalidOperationException("body"),
                deadline));
    }

    [Test]
    public void RunBoundedAsync_WhenTheBodyFaults_PropagatesTheFailure()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        Task<bool> faulted = Task.FromException<bool>(new InvalidOperationException("body"));

        Assert.ThrowsAsync<InvalidOperationException>(
            async () => await clock.RunBoundedAsync(_ => faulted, deadline));
    }

    [Test]
    public void RunBoundedAsync_WithNullBody_Throws()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<ArgumentNullException>(
            async () => await clock.RunBoundedAsync<bool>(null!, deadline));
    }

    [Test]
    public async Task TryDelayAsync_WithZeroDelayAndACanceledToken_ReturnsFalse()
    {
        var clock = new ScenarioClock(new ManualTimeProvider());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.That(await clock.TryDelayAsync(TimeSpan.Zero, cancellation.Token), Is.False);
    }

    [Test]
    public async Task TryDelayAsync_WhenTheTimerFiresBeforeTheTokenIsCanceled_ReturnsTrue()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        using var cancellation = new CancellationTokenSource();

        Task<bool> delay = clock.TryDelayAsync(TimeSpan.FromSeconds(1), cancellation.Token);
        provider.Advance(TimeSpan.FromSeconds(1));
        cancellation.Cancel();

        Assert.That(await delay, Is.True);
    }

    [Test]
    public async Task WaitAsync_WithAnAlreadyCompletedTaskAndAnExpiredDeadline_Completes()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        provider.Advance(TimeSpan.FromSeconds(1));

        await clock.WaitAsync(Task.CompletedTask, deadline);
    }

    [Test]
    public void WaitAsync_WithAFaultedCompletedTaskAndAnExpiredDeadline_PropagatesTheFailure()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        provider.Advance(TimeSpan.FromSeconds(1));
        Task faulted = Task.FromException(new InvalidOperationException("task"));

        Assert.ThrowsAsync<InvalidOperationException>(
            async () => await clock.WaitAsync(faulted, deadline));
    }

    [Test]
    public void WaitAsync_WithAnAlreadyCanceledTokenAndAPendingTask_ThrowsOperationCanceled()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await clock.WaitAsync(never, deadline, cancellation.Token));
    }

    [Test]
    public async Task WaitAsync_WhenTheTaskCompletesWithACancelableToken_Completes()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var completion = new TaskCompletionSource<bool>();
        using var cancellation = new CancellationTokenSource();

        Task wait = clock.WaitAsync(completion.Task, deadline, cancellation.Token);
        completion.SetResult(true);
        await wait;

        cancellation.Cancel();
    }

    [Test]
    public void RunBoundedAsync_WithAnAlreadyCanceledTokenAndAPendingBody_ThrowsOperationCanceled()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await clock.RunBoundedAsync(_ => never, deadline, cancellation.Token));
    }

    [Test]
    public async Task RunBoundedAsync_WithAnAlreadyCompletedBodyAndACanceledToken_ReturnsTheResult()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        int result = await clock.RunBoundedAsync(
            _ => Task.FromResult(7),
            deadline,
            cancellation.Token);

        Assert.That(result, Is.EqualTo(7));
    }

    [Test]
    public async Task RunBoundedAsync_WhenTheBodyCompletesWithACancelableToken_ReturnsTheResult()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var completion = new TaskCompletionSource<int>();
        using var cancellation = new CancellationTokenSource();

        Task<int> run = clock.RunBoundedAsync(_ => completion.Task, deadline, cancellation.Token);
        completion.SetResult(9);
        int result = await run;

        Assert.That(result, Is.EqualTo(9));
        cancellation.Cancel();
    }

    [Test]
    public void Constructor_WithNullTimeProvider_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ScenarioClock(null!));
    }

    [Test]
    public void Constructor_WithNonPositiveTimestampFrequency_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new ScenarioClock(new FixedFrequencyTimeProvider(0)));
        Assert.Throws<ArgumentException>(
            () => new ScenarioClock(new FixedFrequencyTimeProvider(-1)));
    }

    [Test]
    public void TryDelayAsync_WithAnAlreadyCanceledToken_DoesNotCreateATimer()
    {
        var provider = new TimerProbeTimeProvider();
        var clock = new ScenarioClock(provider);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Task<bool> delay = clock.TryDelayAsync(TimeSpan.FromSeconds(1), cancellation.Token);

        Assert.That(delay.IsCompleted, Is.True);
        Assert.That(delay.Result, Is.False);
        Assert.That(provider.TimerRequests, Is.Zero);
    }

    [Test]
    public void WaitAsync_WithAnAlreadyCanceledToken_DoesNotCreateATimer()
    {
        var provider = new TimerProbeTimeProvider();
        var clock = new ScenarioClock(provider);
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await clock.WaitAsync(
                never,
                new Deadline(TimeSpan.FromSeconds(1).Ticks),
                cancellation.Token));
        Assert.That(provider.TimerRequests, Is.Zero);
    }

    [Test]
    public void RunBoundedAsync_WithAnAlreadyCanceledToken_DoesNotCreateATimer()
    {
        var provider = new TimerProbeTimeProvider();
        var clock = new ScenarioClock(provider);
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await clock.RunBoundedAsync(
                _ => never,
                new Deadline(TimeSpan.FromSeconds(1).Ticks),
                cancellation.Token));
        Assert.That(provider.TimerRequests, Is.Zero);
    }

    [Test]
    public void WaitAsync_WithAnAlreadyCanceledTokenAndAnExpiredDeadline_ThrowsTimeout()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        provider.Advance(TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<TimeoutException>(
            async () => await clock.WaitAsync(never, deadline, cancellation.Token));
    }

    [Test]
    public void RunBoundedAsync_WithAnAlreadyCanceledTokenAndAnExpiredDeadline_ThrowsTimeout()
    {
        var provider = new ManualTimeProvider();
        var clock = new ScenarioClock(provider);
        Deadline deadline = clock.After(clock.Now, TimeSpan.FromSeconds(1));
        var never = new TaskCompletionSource<bool>().Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        provider.Advance(TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<TimeoutException>(
            async () => await clock.RunBoundedAsync(_ => never, deadline, cancellation.Token));
    }

    /// <summary>
    /// Minimal <see cref="TimeProvider"/> with a fixed timestamp frequency for conversion tests
    /// that do not need timers.
    /// </summary>
    private sealed class FixedFrequencyTimeProvider : TimeProvider
    {
        private readonly long _frequency;

        public FixedFrequencyTimeProvider(long frequency)
        {
            _frequency = frequency;
        }

        public override long TimestampFrequency
        {
            get { return _frequency; }
        }

        public override long GetTimestamp()
        {
            return 0;
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// <see cref="TimeProvider"/> that fails if a timer is requested, proving the pre-canceled fast
    /// path does not allocate one.
    /// </summary>
    private sealed class TimerProbeTimeProvider : TimeProvider
    {
        public int TimerRequests { get; private set; }

        public override long TimestampFrequency
        {
            get { return TimeSpan.TicksPerSecond; }
        }

        public override long GetTimestamp()
        {
            return 0;
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            TimerRequests++;
            throw new NotSupportedException();
        }
    }
}
