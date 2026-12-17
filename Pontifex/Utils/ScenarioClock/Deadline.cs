using System;
using System.Globalization;

namespace Pontifex.Utils
{
    /// <summary>
    /// An absolute point in time produced by one <see cref="IScenarioClock"/>.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>Opaque value</b>: <see cref="Timestamp"/> is expressed in the producing
    /// clock's timestamp units. It is not a <see cref="DateTime"/>, a <see cref="TimeSpan"/>, or a
    /// millisecond count, and it must not be compared or combined with a value from another
    /// clock.</description></item>
    /// <item><description><b>Arithmetic</b>: a later deadline is produced by
    /// <see cref="IScenarioClock.After"/>. Adding a duration to <see cref="Timestamp"/> directly
    /// bypasses the clock's unit conversion and its overflow guard.</description></item>
    /// <item><description><b>Ownership</b>: a deadline is meaningful only to the clock that produced it.
    /// Passing it to a different clock is a programming error that the type cannot detect at
    /// runtime.</description></item>
    /// <item><description><b>Construction</b>: consumers obtain deadlines from a clock. The public
    /// constructor exists for clock implementations that translate their own timestamps.</description></item>
    /// </list>
    /// </remarks>
    public readonly struct Deadline : IEquatable<Deadline>
    {
        /// <summary>
        /// Initializes a deadline from a raw clock timestamp.
        /// </summary>
        /// <param name="timestamp">The timestamp in the producing clock's units.</param>
        public Deadline(long timestamp)
        {
            Timestamp = timestamp;
        }

        /// <summary>
        /// Gets the raw timestamp in the producing clock's units.
        /// </summary>
        public long Timestamp { get; }

        /// <summary>
        /// Returns <see langword="true"/> when both deadlines denote the same timestamp.
        /// </summary>
        /// <param name="other">The deadline to compare with.</param>
        public bool Equals(Deadline other)
        {
            return Timestamp == other.Timestamp;
        }

        /// <inheritdoc/>
        public override bool Equals(object? obj)
        {
            return obj is Deadline other && Equals(other);
        }

        /// <inheritdoc/>
        public override int GetHashCode()
        {
            return Timestamp.GetHashCode();
        }

        /// <summary>
        /// Returns <see langword="true"/> when both deadlines denote the same timestamp.
        /// </summary>
        public static bool operator ==(Deadline left, Deadline right)
        {
            return left.Equals(right);
        }

        /// <summary>
        /// Returns <see langword="true"/> when the deadlines denote different timestamps.
        /// </summary>
        public static bool operator !=(Deadline left, Deadline right)
        {
            return !left.Equals(right);
        }

        /// <inheritdoc/>
        public override string ToString()
        {
            return Timestamp.ToString(CultureInfo.InvariantCulture);
        }
    }
}
