using System;
using System.Threading.Tasks;
using Scriba;

namespace Pontifex.EndToEndScenarios;

[TestFixture]
[Category("EndToEnd.ScenarioEngine")]
public sealed class ErrorRecordingConsumerTests
{
    [Test]
    public void Error_message_is_recorded()
    {
        var consumer = new ErrorRecordingConsumer();
        var logger = new Logger(new ILogConsumer[] { consumer });

        logger.e("boom {0}", 7);

        Assert.Multiple(() =>
        {
            Assert.That(consumer.HasError, Is.True);
            Assert.That(consumer.FirstError, Does.StartWith("ERROR: "));
            Assert.That(consumer.FirstError, Does.Contain("boom 7"));
        });
    }

    [Test]
    public void Warnings_are_not_recorded()
    {
        var consumer = new ErrorRecordingConsumer();
        var logger = new Logger(new ILogConsumer[] { consumer });

        logger.w("warning only");

        Assert.Multiple(() =>
        {
            Assert.That(consumer.HasError, Is.False);
            Assert.That(consumer.FirstError, Is.Null);
        });
    }

    [Test]
    public void Only_the_first_error_is_kept()
    {
        var consumer = new ErrorRecordingConsumer();
        var logger = new Logger(new ILogConsumer[] { consumer });

        logger.e("first");
        logger.e("second");

        Assert.Multiple(() =>
        {
            Assert.That(consumer.FirstError, Does.Contain("first"));
            Assert.That(consumer.FirstError, Does.Not.Contain("second"));
        });
    }

    [Test]
    public void Concurrent_error_logging_keeps_one_first_error()
    {
        var consumer = new ErrorRecordingConsumer();
        var logger = new Logger(new ILogConsumer[] { consumer });

        Parallel.For(0, 200, i => logger.e("concurrent {0}", i));

        Assert.Multiple(() =>
        {
            Assert.That(consumer.HasError, Is.True);
            Assert.That(consumer.FirstError, Does.StartWith("ERROR: "));
        });
    }
}
