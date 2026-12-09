using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Scriba;

namespace Pontifex.EndToEndScenarios;

[TestFixture]
[Category("EndToEnd.ScenarioEngine")]
public sealed class RecordingLoggerTests
{
    [Test]
    public void Error_messages_are_recorded()
    {
        using var logger = new RecordingLogger();
        logger.e("boom {0}", 7);

        Assert.Multiple(() =>
        {
            Assert.That(logger.Errors, Has.Count.EqualTo(1));
            Assert.That(logger.Errors[0].Severity, Is.EqualTo(Severity.ERROR));
            Assert.That(logger.Errors[0].Text, Does.Contain("boom 7"));
        });
    }

    [Test]
    public void Fatal_messages_are_recorded()
    {
        using var logger = new RecordingLogger();
        logger.Fatal("fatal");

        Assert.Multiple(() =>
        {
            Assert.That(logger.Errors, Has.Count.EqualTo(1));
            Assert.That(logger.Errors[0].Severity, Is.EqualTo(Severity.FATAL));
            Assert.That(logger.Errors[0].Text, Does.Contain("fatal"));
        });
    }

    [Test]
    public void Warnings_are_not_reported_as_errors()
    {
        using var logger = new RecordingLogger();
        logger.w("warning only");

        Assert.That(logger.Errors, Is.Empty);
        Assert.DoesNotThrow(() => logger.AssertNoErrors());
    }

    [Test]
    public void Assert_no_errors_throws_when_an_error_was_recorded()
    {
        using var logger = new RecordingLogger();
        logger.e("failure");

        Assert.That(() => logger.AssertNoErrors(), Throws.TypeOf<AssertionException>());
    }

    [Test]
    public void Add_errors_to_converts_each_record_into_a_contextual_exception()
    {
        using var logger = new RecordingLogger();
        logger.e("failure {0}", 1);
        var destination = new List<Exception>();

        logger.AddErrorsTo(destination, "run");

        Assert.Multiple(() =>
        {
            Assert.That(destination, Has.Count.EqualTo(1));
            Assert.That(destination[0], Is.TypeOf<InvalidOperationException>());
            Assert.That(destination[0].Message, Does.StartWith("run: ERROR: "));
            Assert.That(destination[0].Message, Does.Contain("failure 1"));
        });
    }

    [Test]
    public void Add_errors_to_rejects_a_null_destination()
    {
        using var logger = new RecordingLogger();

        Assert.Throws<ArgumentNullException>(
            () => logger.AddErrorsTo(null!, "run"));
    }

    [Test]
    public void Concurrent_logging_and_snapshot_enumeration_lose_no_records()
    {
        using var logger = new RecordingLogger();
        const int count = 2000;
        var observed = new ConcurrentBag<int>();

        Parallel.For(0, count, i =>
        {
            logger.e("concurrent {0}", i);
            foreach (var error in logger.Errors)
            {
                if (error.Text.Contains("concurrent "))
                {
                    _ = observed.Count;
                }
            }
        });

        var errors = logger.Errors;
        Assert.That(errors, Has.Count.EqualTo(count));

        var found = new HashSet<int>();
        foreach (var error in errors)
        {
            int start = error.Text.IndexOf("concurrent ", StringComparison.Ordinal)
                + "concurrent ".Length;
            int end = start;
            while (end < error.Text.Length && char.IsDigit(error.Text[end]))
            {
                end++;
            }

            int value = int.Parse(error.Text[start..end]);
            Assert.That(found.Add(value), Is.True, $"Duplicate record for {value}");
        }

        Assert.That(found, Has.Count.EqualTo(count));
    }
}
