using System;
using System.Linq;
using NUnit.Framework;

namespace Pontifex.EndToEndScenarios;

/// <summary>
/// NUnit-facing assertions over <see cref="RecordingLogger"/>. They live in the
/// test project so the production logger carries no assertion framework.
/// </summary>
public static class RecordingLoggerAssertions
{
    public static void AssertNoErrors(this RecordingLogger logger)
    {
        if (logger is null)
        {
            throw new ArgumentNullException(nameof(logger));
        }

        Assert.That(
            logger.Errors,
            Is.Empty,
            "Unexpected error logs were recorded: "
            + string.Join(" | ", logger.Errors.Select(Format)));
    }

    private static string Format(RecordedLogMessage message) =>
        $"{message.Severity}: {message.Text}";
}
