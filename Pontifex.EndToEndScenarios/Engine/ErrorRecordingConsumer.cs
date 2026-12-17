using System;
using System.IO;
using System.Threading;
using Scriba;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Scriba log consumer that keeps only the first error or fatal message.
    /// </summary>
    public sealed class ErrorRecordingConsumer : ILogConsumer
    {
        private string? _firstError;

        public bool HasError => Volatile.Read(ref _firstError) is not null;

        public string? FirstError => Volatile.Read(ref _firstError);

        public void Message(MessageData logMessage)
        {
            if (logMessage.Severity is not (Severity.ERROR or Severity.FATAL))
            {
                return;
            }

            string text;
            try
            {
                using var writer = new StringWriter();
                logMessage.WriteMessageTo(writer);
                text = writer.ToString();
            }
            catch
            {
                text = logMessage.ToString() ?? string.Empty;
            }

            Interlocked.CompareExchange(
                ref _firstError,
                $"{logMessage.Severity}: {text}",
                null);
        }

        public void AddRef()
        {
        }

        public void Release()
        {
        }
    }
}
