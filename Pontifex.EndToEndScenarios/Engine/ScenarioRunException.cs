using System;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// The single post-validation non-cancellation failure shape of a run.
    /// </summary>
    public sealed class ScenarioRunException : Exception
    {
        public ScenarioRunException(
            Exception primaryException,
            Exception? innerException = null)
            : base(
                (primaryException ?? throw new ArgumentNullException(nameof(primaryException))).Message,
                innerException)
        {
            PrimaryException = primaryException;
        }

        public Exception PrimaryException { get; }
    }
}
