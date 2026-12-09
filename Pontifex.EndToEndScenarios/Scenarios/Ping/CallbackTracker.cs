using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// One entered request callback. Completion lets disposal wait for the callback
    /// to return after admission has already been closed.
    /// </summary>
    internal sealed class CallbackLease
    {
        private readonly TaskCompletionSource<bool> _completion =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completion => _completion.Task;

        public void Complete() => _completion.TrySetResult(true);
    }

    /// <summary>
    /// Tracks entered request callbacks and owns the admission flag. Disposal stops
    /// admission first, so a callback accepted but not yet entered is self-contained
    /// and is never awaited.
    /// </summary>
    internal sealed class CallbackTracker
    {
        private readonly object _gate = new();
        private readonly List<CallbackLease> _active = new();
        private bool _accepting = true;

        /// <summary>
        /// Enters one callback unconditionally. Used by client-side response leases
        /// where admission is always open.
        /// </summary>
        public CallbackLease Enter()
        {
            var lease = new CallbackLease();
            lock (_gate)
            {
                _active.Add(lease);
            }

            return lease;
        }

        /// <summary>
        /// Enters one callback, or returns null when admission has been stopped.
        /// </summary>
        public CallbackLease? TryEnter()
        {
            var lease = new CallbackLease();
            lock (_gate)
            {
                if (!_accepting)
                {
                    return null;
                }

                _active.Add(lease);
            }

            return lease;
        }

        public void Exit(CallbackLease lease)
        {
            if (lease is null)
            {
                throw new ArgumentNullException(nameof(lease));
            }

            lock (_gate)
            {
                _active.Remove(lease);
            }

            lease.Complete();
        }

        public void StopAdmission()
        {
            lock (_gate)
            {
                _accepting = false;
            }
        }

        public CallbackLease[] Snapshot()
        {
            lock (_gate)
            {
                return _active.ToArray();
            }
        }

        public CallbackLease[] StopAdmissionAndSnapshot()
        {
            lock (_gate)
            {
                _accepting = false;
                return _active.ToArray();
            }
        }

        public Task WaitForSnapshotAsync(
            CallbackLease[] snapshot,
            TimeProvider clock,
            long deadlineTimestamp,
            CancellationToken cancellationToken)
        {
            if (snapshot is null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }

            if (snapshot.Length == 0)
            {
                return Task.CompletedTask;
            }

            var tasks = new Task[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                tasks[i] = snapshot[i].Completion;
            }

            return clock.WaitBoundedAsync(Task.WhenAll(tasks),
                deadlineTimestamp,
                cancellationToken);
        }
    }
}
