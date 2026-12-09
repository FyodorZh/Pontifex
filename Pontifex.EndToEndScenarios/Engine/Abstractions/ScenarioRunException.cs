using System;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// The single post-validation non-cancellation failure shape of a run.
    /// Pre-run argument validation throws <see cref="ArgumentException"/> directly.
    /// </summary>
    public sealed class ScenarioRunException : Exception
    {
        public ScenarioRunException(
            Exception primaryException,
            Exception? innerException = null,
            TransportFormulaPair? formulas = null)
            : base(
                (primaryException ?? throw new ArgumentNullException(nameof(primaryException))).Message,
                innerException)
        {
            PrimaryException = primaryException;
            Formulas = formulas;
        }

        public Exception PrimaryException { get; }

        public TransportFormulaPair? Formulas { get; }
    }
}
