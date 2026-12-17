using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios;

/// <summary>
/// Production <see cref="ManualTimeProvider"/> that also signals when a timer with a
/// requested due time is registered. This lets tests advance time only after the
/// subject has actually entered its inter-operation delay or response wait. It is
/// also an <see cref="IScenarioClock"/> so the same object is the seam and the driver.
/// </summary>
/// <remarks>
/// The clock contract lives in <see cref="ManualTimeProvider"/> and is tested in
/// <c>Tests/Pontifex.Tests/ManualTimeProvider</c>. The <see cref="IScenarioClock"/>
/// surface is the production <see cref="ScenarioClock"/> adapter over this clock, tested
/// in <c>Tests/Pontifex.Tests/ScenarioClockTests.cs</c>. This type adds only the timer
/// notification hook; do not add contract assertions or a second clock implementation
/// here.
/// </remarks>
public sealed class TestClock : ManualTimeProvider, IScenarioClock
{
    private readonly object _gate = new();
    private readonly ScenarioClock _clock;
    private readonly HashSet<long> _registeredTicks = new();
    private readonly List<(long Ticks, TaskCompletionSource<bool> Signal)> _waiters = new();
    private readonly List<(int Count, TaskCompletionSource<bool> Signal)> _registrationWaiters = new();
    private int _registrationCount;

    public TestClock()
    {
        _clock = new ScenarioClock(this);
    }

    public bool HasTimer(TimeSpan dueTime)
    {
        lock (_gate)
        {
            return _registeredTicks.Contains(dueTime.Ticks);
        }
    }

    public Task WaitForTimerAsync(TimeSpan dueTime)
    {
        long ticks = dueTime.Ticks;
        lock (_gate)
        {
            if (_registeredTicks.Contains(ticks))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((ticks, signal));
            return signal.Task;
        }
    }

    public Task WaitForTimerRegistrationAsync(int count)
    {
        lock (_gate)
        {
            if (_registrationCount >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _registrationWaiters.Add((count, signal));
            return signal.Task;
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        ITimer timer = base.CreateTimer(callback, state, dueTime, period);
        Notify(dueTime.Ticks);
        return timer;
    }

    public Deadline Now => _clock.Now;

    public Deadline After(Deadline from, TimeSpan duration) => _clock.After(from, duration);

    public TimeSpan Remaining(Deadline deadline) => _clock.Remaining(deadline);

    public TimeSpan Elapsed(Deadline from, Deadline to) => _clock.Elapsed(from, to);

    public Task<bool> TryDelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        => _clock.TryDelayAsync(delay, cancellationToken);

    public Task WaitAsync(
        Task task,
        Deadline deadline,
        CancellationToken cancellationToken = default)
        => _clock.WaitAsync(task, deadline, cancellationToken);

    public Task<T> RunBoundedAsync<T>(
        Func<Deadline, Task<T>> body,
        Deadline deadline,
        CancellationToken cancellationToken = default)
        => _clock.RunBoundedAsync(body, deadline, cancellationToken);

    private void Notify(long ticks)
    {
        List<TaskCompletionSource<bool>> ready = new();
        List<TaskCompletionSource<bool>> registrationsReady = new();
        lock (_gate)
        {
            _registeredTicks.Add(ticks);
            _registrationCount++;
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Ticks == ticks)
                {
                    ready.Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }

            for (int i = _registrationWaiters.Count - 1; i >= 0; i--)
            {
                if (_registrationWaiters[i].Count <= _registrationCount)
                {
                    registrationsReady.Add(_registrationWaiters[i].Signal);
                    _registrationWaiters.RemoveAt(i);
                }
            }
        }

        foreach (var signal in ready)
        {
            signal.TrySetResult(true);
        }

        foreach (var signal in registrationsReady)
        {
            signal.TrySetResult(true);
        }
    }
}
