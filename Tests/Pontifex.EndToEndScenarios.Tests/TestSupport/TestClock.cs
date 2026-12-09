namespace Pontifex.EndToEndScenarios;

/// <summary>
/// Manual clock wrapper that also signals when a timer with a requested due time
/// is registered. This lets tests advance time only after the subject has
/// actually entered its inter-operation delay or response wait.
/// </summary>
public sealed class TestClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly ManualTimeProvider _inner = new();
    private readonly HashSet<long> _registeredTicks = new();
    private readonly List<(long Ticks, TaskCompletionSource<bool> Signal)> _waiters = new();

    public override long TimestampFrequency => _inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

    public override long GetTimestamp() => _inner.GetTimestamp();

    public void Advance(TimeSpan delta) => _inner.Advance(delta);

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

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        ITimer timer = _inner.CreateTimer(callback, state, dueTime, period);
        Notify(dueTime.Ticks);
        return timer;
    }

    private void Notify(long ticks)
    {
        List<TaskCompletionSource<bool>> ready = new();
        lock (_gate)
        {
            _registeredTicks.Add(ticks);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Ticks == ticks)
                {
                    ready.Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }
        }

        foreach (var signal in ready)
        {
            signal.TrySetResult(true);
        }
    }
}
