using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.Utils
{
    /// <summary>
    /// Absolute-deadline arithmetic and bounded waits on one clock.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>Purpose</b>: a run needs only three time operations — read the current
    /// point, turn a budget into an absolute deadline, and wait until that deadline while a task
    /// completes. This interface exposes exactly that. It deliberately has no UTC time, no time zone,
    /// and no raw timer, so an implementation can be driven by a caller-controlled virtual
    /// clock.</description></item>
    /// <item><description><b>Absolute deadlines</b>: a budget is converted once with
    /// <see cref="After"/> and then passed down unchanged. A bounded wait accepts a deadline, never a
    /// duration, so a nested wait cannot restart the budget.</description></item>
    /// <item><description><b>Units</b>: deadlines use the clock's own timestamp units and are not
    /// comparable across clocks. <see cref="Remaining"/> and <see cref="Elapsed"/> translate a delta
    /// into a <see cref="TimeSpan"/>; both clamp a non-positive delta to
    /// <see cref="TimeSpan.Zero"/> and round a fractional result up.</description></item>
    /// <item><description><b>Cancellation</b>: every bounded wait observes the caller's
    /// <see cref="CancellationToken"/> in addition to the deadline. Losing the deadline throws
    /// <see cref="TimeoutException"/>; losing to the token throws
    /// <see cref="OperationCanceledException"/>. An already-completed task or body returns its
    /// result even when the deadline has expired or the token is canceled. Otherwise an
    /// already-expired deadline is reported before an already-canceled token, and for a live wait
    /// whichever event occurs first wins.</description></item>
    /// <item><description><b>Timer limits</b>: bounded waits use the underlying provider's timer, so
    /// a wait longer than that provider's maximum timer delay can be rejected with
    /// <see cref="ArgumentOutOfRangeException"/>.</description></item>
    /// <item><description><b>Determinism</b>: an implementation may run on a manual clock, so a test
    /// can prove that a wait was armed before it advances time.</description></item>
    /// </list>
    /// </remarks>
    public interface IScenarioClock
    {
        /// <summary>
        /// Gets the current point in time on this clock.
        /// </summary>
        Deadline Now { get; }

        /// <summary>
        /// Returns the deadline that lies <paramref name="duration"/> after <paramref name="from"/>.
        /// </summary>
        /// <param name="from">The starting deadline.</param>
        /// <param name="duration">A non-negative duration.</param>
        /// <returns>The deadline <paramref name="from"/> plus <paramref name="duration"/>, rounded up to
        /// a whole timestamp unit.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is
        /// negative.</exception>
        /// <exception cref="OverflowException">The result does not fit the timestamp range.</exception>
        Deadline After(Deadline from, TimeSpan duration);

        /// <summary>
        /// Returns the time left before <paramref name="deadline"/>.
        /// </summary>
        /// <param name="deadline">The deadline to measure.</param>
        /// <returns>The remaining time, rounded up; <see cref="TimeSpan.Zero"/> when the deadline has
        /// already been reached.</returns>
        TimeSpan Remaining(Deadline deadline);

        /// <summary>
        /// Returns the time between two deadlines.
        /// </summary>
        /// <param name="from">The earlier deadline.</param>
        /// <param name="to">The later deadline.</param>
        /// <returns>The elapsed time, rounded up; <see cref="TimeSpan.Zero"/> when
        /// <paramref name="to"/> is not after <paramref name="from"/>.</returns>
        TimeSpan Elapsed(Deadline from, Deadline to);

        /// <summary>
        /// Waits for <paramref name="delay"/> on this clock.
        /// </summary>
        /// <param name="delay">The delay to wait. A non-positive delay completes immediately;
        /// <see cref="Timeout.InfiniteTimeSpan"/> is rejected.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <returns><see langword="true"/> when the delay elapsed; <see langword="false"/> when
        /// <paramref name="cancellationToken"/> won.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is
        /// <see cref="Timeout.InfiniteTimeSpan"/> or exceeds the underlying provider's maximum timer
        /// delay.</exception>
        Task<bool> TryDelayAsync(TimeSpan delay, CancellationToken cancellationToken = default);

        /// <summary>
        /// Waits for <paramref name="task"/> to complete, bounded by <paramref name="deadline"/>.
        /// </summary>
        /// <param name="task">The task to wait for.</param>
        /// <param name="deadline">The absolute deadline of the wait.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <returns>A task that completes when <paramref name="task"/> completes, and then rethrows its
        /// failure if it failed.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="task"/> is
        /// <see langword="null"/>.</exception>
        /// <exception cref="TimeoutException">The deadline was reached before the task
        /// completed.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> won before
        /// the task completed.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The remaining wait time exceeds the
        /// underlying provider's maximum timer delay.</exception>
        Task WaitAsync(Task task, Deadline deadline, CancellationToken cancellationToken = default);

        /// <summary>
        /// Runs <paramref name="body"/> and returns its result, bounded by
        /// <paramref name="deadline"/>.
        /// </summary>
        /// <param name="body">The operation to run. It receives the same deadline that bounds the
        /// wait, so a nested wait cannot restart the budget.</param>
        /// <param name="deadline">The absolute deadline of the wait.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <typeparam name="T">The result type of <paramref name="body"/>.</typeparam>
        /// <returns>The result of <paramref name="body"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="body"/> is
        /// <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException"><paramref name="body"/> returned
        /// <see langword="null"/>.</exception>
        /// <exception cref="TimeoutException">The deadline was reached before the operation
        /// completed. The abandoned operation keeps running and its failure is observed, not
        /// rethrown.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> won before
        /// the operation completed.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The remaining wait time exceeds the
        /// underlying provider's maximum timer delay.</exception>
        Task<T> RunBoundedAsync<T>(
            Func<Deadline, Task<T>> body,
            Deadline deadline,
            CancellationToken cancellationToken = default);
    }
}
