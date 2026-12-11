using Pontifex.Utils;

namespace Pontifex.Factory.Tests.RRConverter.Harness.Tests;

[TestFixture]
[Category("Factory.RRConverter.Harness")]
public sealed class TrackingMemoryRentalTests
{
    [Test]
    public void AcquireAndRelease_AcquiredMinusReleasedEqualsLive()
    {
        var rental = new TrackingMemoryRental();

        Assert.That(rental.Acquired, Is.EqualTo(0));
        Assert.That(rental.Live, Is.EqualTo(0));
        Assert.That(rental.Errors, Is.Zero);

        UnionDataList frame = rental.CollectablePool.Acquire<UnionDataList>();

        Assert.That(rental.Acquired, Is.EqualTo(1));
        Assert.That(rental.Released, Is.EqualTo(0));
        Assert.That(rental.Live, Is.EqualTo(1));
        Assert.That(rental.Acquired - rental.Released, Is.EqualTo(rental.Live));

        frame.Release();

        Assert.That(rental.Acquired, Is.EqualTo(1));
        Assert.That(rental.Released, Is.EqualTo(1));
        Assert.That(rental.Live, Is.EqualTo(0));
        Assert.That(rental.Acquired - rental.Released, Is.EqualTo(rental.Live));
        Assert.That(rental.Errors, Is.Zero);
    }

    [Test]
    public void AcquireAfterRelease_CountsTheLiveResourceOnce()
    {
        var rental = new TrackingMemoryRental();

        UnionDataList first = rental.CollectablePool.Acquire<UnionDataList>();
        first.Release();
        UnionDataList second = rental.CollectablePool.Acquire<UnionDataList>();

        Assert.That(rental.Acquired, Is.EqualTo(2));
        Assert.That(rental.Released, Is.EqualTo(1));
        Assert.That(rental.Live, Is.EqualTo(1));
        Assert.That(rental.Acquired - rental.Released, Is.EqualTo(rental.Live));

        second.Release();

        Assert.That(rental.Acquired, Is.EqualTo(2));
        Assert.That(rental.Released, Is.EqualTo(2));
        Assert.That(rental.Live, Is.EqualTo(0));
        Assert.That(rental.Errors, Is.Zero);
    }
}
