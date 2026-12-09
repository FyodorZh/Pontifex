using Scriba;

namespace Pontifex.EndToEndScenarios
{
    public readonly struct RecordedLogMessage
    {
        public RecordedLogMessage(Severity severity, string text)
        {
            Severity = severity;
            Text = text;
        }

        public Severity Severity { get; }

        public string Text { get; }
    }
}
