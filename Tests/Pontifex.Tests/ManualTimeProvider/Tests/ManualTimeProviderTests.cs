using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Pontifex.Utils;

namespace Pontifex.Tests.Clocks;

[TestFixture]
[Category("ManualTimeProvider")]
public sealed class ManualTimeProviderTests
{
    private const long MaxMilliseconds = uint.MaxValue - 1L;

    [Test]
    public void GetTimestamp_StartsAtZero()
    {
        var clock = new ManualTimeProvider();

        Assert.That(clock.GetTimestamp(), Is.Zero);
    }

    [Test]
    public void TimestampFrequency_IsTicksPerSecond()
    {
        var clock = new ManualTimeProvider();

        Assert.That(clock.TimestampFrequency, Is.EqualTo(TimeSpan.TicksPerSecond));
    }

    [Test]
    public void GetUtcNow_StartsAtUnixEpochByDefault()
    {
        var clock = new ManualTimeProvider();

        Assert.That(clock.GetUtcNow(), Is.EqualTo(DateTimeOffset.UnixEpoch));
    }

    [Test]
    public void GetUtcNow_StartsAtTheInjectedStart()
    {
        var start = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);

        Assert.That(clock.GetUtcNow(), Is.EqualTo(start));
    }

    [Test]
    public void Advance_MovesTheTimestampAndUtcNow()
    {
        var clock = new ManualTimeProvider();

        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromSeconds(2).Ticks));
            Assert.That(clock.GetUtcNow(), Is.EqualTo(DateTimeOffset.UnixEpoch.AddSeconds(2)));
        });
    }

    [Test]
    public void Advance_WithNoDueTimers_MovesTheTimestampToTheTarget()
    {
        var clock = new ManualTimeProvider();
        using var timer = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.That(clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromSeconds(3).Ticks));
    }

    [Test]
    public void Advance_WithNegativeDelta_Throws()
    {
        var clock = new ManualTimeProvider();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => clock.Advance(TimeSpan.FromTicks(-1)));
    }

    [Test]
    public void CreateTimer_WithNullCallback_Throws()
    {
        var clock = new ManualTimeProvider();

        Assert.Throws<ArgumentNullException>(
            () => clock.CreateTimer(null!, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan));
    }

    [Test]
    public void CreateTimer_WithNegativeDueTime_Throws()
    {
        var clock = new ManualTimeProvider();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => clock.CreateTimer(_ => { }, null, TimeSpan.FromTicks(-1), Timeout.InfiniteTimeSpan));
    }

    [Test]
    public void CreateTimer_WithNegativePeriod_Throws()
    {
        var clock = new ManualTimeProvider();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => clock.CreateTimer(_ => { }, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(-2)));
    }

    [Test]
    public void CreateTimer_WithDueTimeAtMaxMilliseconds_IsAccepted()
    {
        var clock = new ManualTimeProvider();
        using var timer = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromTicks(MaxMilliseconds * TimeSpan.TicksPerMillisecond),
            Timeout.InfiniteTimeSpan);

        Assert.That(clock.PendingTimerCount, Is.EqualTo(1));
    }

    [Test]
    public void CreateTimer_WithDueTimeAboveMaxMilliseconds_Throws()
    {
        var clock = new ManualTimeProvider();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => clock.CreateTimer(
                _ => { },
                null,
                TimeSpan.FromTicks((MaxMilliseconds + 1) * TimeSpan.TicksPerMillisecond),
                Timeout.InfiniteTimeSpan));
    }

    [Test]
    public void CreateTimer_WithPeriodAboveMaxMilliseconds_Throws()
    {
        var clock = new ManualTimeProvider();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => clock.CreateTimer(
                _ => { },
                null,
                TimeSpan.Zero,
                TimeSpan.FromTicks((MaxMilliseconds + 1) * TimeSpan.TicksPerMillisecond)));
    }

    [Test]
    public void CreateTimer_WithInfiniteDueTime_NeverFiresAndIsNotPending()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromDays(1));

        Assert.Multiple(() =>
        {
            Assert.That(fired, Is.Zero);
            Assert.That(clock.PendingTimerCount, Is.Zero);
        });
    }

    [Test]
    public void CreateTimer_WithZeroDueTime_FiresOnTheNextAdvance()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.Zero,
            Timeout.InfiniteTimeSpan);

        Assert.That(fired, Is.Zero);

        clock.Advance(TimeSpan.Zero);

        Assert.That(fired, Is.EqualTo(1));
    }

    [Test]
    public void Advance_FiresDueTimersInDueTimeOrder()
    {
        var clock = new ManualTimeProvider();
        var order = new List<string>();
        using var late = clock.CreateTimer(
            _ => order.Add("late"),
            null,
            TimeSpan.FromSeconds(2),
            Timeout.InfiniteTimeSpan);
        using var early = clock.CreateTimer(
            _ => order.Add("early"),
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.That(order, Is.EqualTo(new[] { "early", "late" }));
    }

    [Test]
    public void Advance_FiresSameDueTimersInRegistrationOrder()
    {
        var clock = new ManualTimeProvider();
        var order = new List<string>();
        using var first = clock.CreateTimer(
            _ => order.Add("first"),
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);
        using var second = clock.CreateTimer(
            _ => order.Add("second"),
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.That(order, Is.EqualTo(new[] { "first", "second" }));
    }

    [Test]
    public void Advance_DoesNotFireAFutureTimer()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.FromSeconds(2),
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(fired, Is.Zero);
            Assert.That(clock.PendingTimerCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void Advance_MovesTheClockToEachTimerDueTime()
    {
        var clock = new ManualTimeProvider();
        long seen = -1;
        using var timer = clock.CreateTimer(
            _ => seen = clock.GetTimestamp(),
            null,
            TimeSpan.FromSeconds(2),
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(seen, Is.EqualTo(TimeSpan.FromSeconds(2).Ticks));
            Assert.That(clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromSeconds(5).Ticks));
        });
    }

    [Test]
    public void Advance_FiresATimerScheduledByACallbackInTheSameAdvance()
    {
        var clock = new ManualTimeProvider();
        var order = new List<int>();
        ITimer? inner = null;
        using var outer = clock.CreateTimer(
            _ =>
            {
                order.Add(1);
                inner = clock.CreateTimer(
                    _ => order.Add(2),
                    null,
                    TimeSpan.Zero,
                    Timeout.InfiniteTimeSpan);
            },
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(1));

        inner?.Dispose();
        Assert.That(order, Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public void Advance_WhenACallbackThrows_PropagatesAndConsumesTheTimer()
    {
        var clock = new ManualTimeProvider();
        using var timer = clock.CreateTimer(
            _ => throw new InvalidOperationException("boom"),
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        Assert.That(
            () => clock.Advance(TimeSpan.FromSeconds(1)),
            Throws.TypeOf<InvalidOperationException>());

        Assert.Multiple(() =>
        {
            Assert.That(clock.PendingTimerCount, Is.Zero);
            Assert.That(clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromSeconds(1).Ticks));
        });
    }

    [Test]
    public void Advance_FromWithinACallback_RunsTheNestedAdvance()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ =>
            {
                fired++;
                clock.Advance(TimeSpan.FromSeconds(1));
            },
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(fired, Is.EqualTo(1));
            Assert.That(clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromSeconds(2).Ticks));
        });
    }

    [Test]
    public void Advance_FromTwoThreads_AppliesBothDeltas()
    {
        var clock = new ManualTimeProvider();
        using var barrier = new Barrier(2);
        Task first = Task.Run(() =>
        {
            barrier.SignalAndWait();
            clock.Advance(TimeSpan.FromSeconds(1));
        });
        Task second = Task.Run(() =>
        {
            barrier.SignalAndWait();
            clock.Advance(TimeSpan.FromSeconds(1));
        });

        Task.WaitAll(first, second);

        Assert.That(clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromSeconds(2).Ticks));
    }

    [Test]
    public void Timer_WithZeroPeriod_FiresOnlyOnce()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fired, Is.EqualTo(1));
        Assert.That(clock.PendingTimerCount, Is.Zero);

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(fired, Is.EqualTo(1));
    }

    [Test]
    public void Timer_WithPeriodicPeriod_FiresOnEachElapsedPeriod()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fired, Is.EqualTo(1));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fired, Is.EqualTo(1));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Multiple(() =>
        {
            Assert.That(fired, Is.EqualTo(2));
            Assert.That(clock.PendingTimerCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void Timer_WithPeriodicPeriod_FiresOncePerPeriodWithinALargeAdvance()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2));

        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.That(fired, Is.EqualTo(5));
    }

    [Test]
    public void Change_ReArmsADisabledTimer()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        Assert.That(clock.PendingTimerCount, Is.Zero);

        bool changed = timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        Assert.That(changed, Is.True);
        Assert.That(clock.PendingTimerCount, Is.EqualTo(1));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fired, Is.EqualTo(1));
    }

    [Test]
    public void Change_DisablesAPeriodicTimer()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fired, Is.EqualTo(1));

        bool changed = timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(clock.PendingTimerCount, Is.Zero);
        });

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(fired, Is.EqualTo(1));
    }

    [Test]
    public void Change_WithNegativeDueTime_Throws()
    {
        var clock = new ManualTimeProvider();
        using var timer = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => timer.Change(TimeSpan.FromTicks(-1), Timeout.InfiniteTimeSpan));
    }

    [Test]
    public void Change_WithNegativePeriod_Throws()
    {
        var clock = new ManualTimeProvider();
        using var timer = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => timer.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(-2)));
    }

    [Test]
    public void Change_FromWithinTheCallback_ReplacesThePeriodicSchedule()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        ITimer? timer = null;
        timer = clock.CreateTimer(
            _ =>
            {
                fired++;
                if (fired == 1)
                {
                    timer!.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
                }
            },
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fired, Is.EqualTo(1));

        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(fired, Is.EqualTo(1));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fired, Is.EqualTo(2));

        timer.Dispose();
    }

    [Test]
    public void Change_FromWithinTheCallback_ToInfiniteDueTime_DisablesThePeriodicTimer()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        ITimer? timer = null;
        timer = clock.CreateTimer(
            _ =>
            {
                fired++;
                timer!.Change(Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(1));
            },
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(fired, Is.EqualTo(1));
            Assert.That(clock.PendingTimerCount, Is.Zero);
        });

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(fired, Is.EqualTo(1));

        timer.Dispose();
    }

    [Test]
    public void Dispose_AfterChange_ReturnsFalse()
    {
        var clock = new ManualTimeProvider();
        ITimer timer = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);
        timer.Dispose();

        Assert.That(
            timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan),
            Is.False);
    }

    [Test]
    public void Dispose_RemovesTheTimerWithoutFiringIt()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        ITimer timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);
        Assert.That(clock.PendingTimerCount, Is.EqualTo(1));

        timer.Dispose();

        Assert.That(clock.PendingTimerCount, Is.Zero);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(fired, Is.Zero);
    }

    [Test]
    public void Dispose_IsIdempotent()
    {
        var clock = new ManualTimeProvider();
        ITimer timer = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        timer.Dispose();
        timer.Dispose();

        Assert.That(clock.PendingTimerCount, Is.Zero);
    }

    [Test]
    public async Task DisposeAsync_RemovesTheTimerWithoutFiringIt()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        ITimer timer = clock.CreateTimer(
            _ => fired++,
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);

        await timer.DisposeAsync();

        Assert.That(clock.PendingTimerCount, Is.Zero);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(fired, Is.Zero);
    }

    [Test]
    public void Dispose_FromWithinTheCallback_StopsAPeriodicTimer()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        ITimer? timer = null;
        timer = clock.CreateTimer(
            _ =>
            {
                fired++;
                timer!.Dispose();
            },
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(fired, Is.EqualTo(1));
            Assert.That(clock.PendingTimerCount, Is.Zero);
        });
    }

    [Test]
    public void PendingTimerCount_CountsScheduledTimersOnly()
    {
        var clock = new ManualTimeProvider();
        using var infinite = clock.CreateTimer(
            _ => { },
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        using var due = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan);
        using var periodic = clock.CreateTimer(
            _ => { },
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Assert.That(clock.PendingTimerCount, Is.EqualTo(2));

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.That(clock.PendingTimerCount, Is.EqualTo(1));
    }
}
