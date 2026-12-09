using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Counts in-flight factory calls, created handlers, and stopped handlers so a
    /// scenario can prove quiescence before it disposes a transport.
    /// </summary>
    internal sealed class ServerHandlerTracker
    {
        private readonly object _gate = new();
        private TaskCompletionSource<bool> _allStopped =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _creating;
        private int _created;
        private int _stopped;

        public ServerHandlerTracker()
        {
            _allStopped.TrySetResult(true);
        }

        public void BeginCreate()
        {
            lock (_gate)
            {
                _creating++;
                if (_allStopped.Task.IsCompleted)
                {
                    _allStopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }

        public void CompleteCreate(bool created)
        {
            lock (_gate)
            {
                if (created)
                {
                    _created++;
                }

                _creating--;
                CompleteIfReadyLocked();
            }
        }

        public void HandlerStopped()
        {
            lock (_gate)
            {
                _stopped++;
                CompleteIfReadyLocked();
            }
        }

        public async Task WaitForAllStoppedAsync(
            TimeProvider clock,
            long deadlineTimestamp,
            string timeoutMessage,
            CancellationToken cancellationToken = default)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            while (true)
            {
                Task completion;
                lock (_gate)
                {
                    if (IsCompleteLocked())
                    {
                        return;
                    }

                    completion = _allStopped.Task;
                }

                TimeSpan remaining = clock.Remaining(deadlineTimestamp);
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException(timeoutMessage);
                }

                try
                {
                    await clock
                        .WaitForCompletionAsync(completion, remaining, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    lock (_gate)
                    {
                        if (IsCompleteLocked())
                        {
                            return;
                        }
                    }

                    throw new TimeoutException(timeoutMessage);
                }
            }
        }

        private bool IsCompleteLocked() => _creating == 0 && _stopped >= _created;

        private void CompleteIfReadyLocked()
        {
            if (IsCompleteLocked())
            {
                _allStopped.TrySetResult(true);
            }
        }
    }
}
