using System;
using System.Collections.Generic;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios;

[TestFixture]
[Category("EndToEnd.PingScenario")]
public sealed class PingPayloadTests
{
    private const int TenBytePayload = 10;
    private const int OneMebibytePayload = 1024 * 1024;

    [Test]
    public void Create_produces_exactly_ten_serialized_bytes()
    {
        UnionDataList payload = PingPayload.Create(MemoryRental.Shared, TenBytePayload, 0);
        try
        {
            Assert.That(PingPayload.PayloadSize(payload), Is.EqualTo(TenBytePayload));
            Assert.DoesNotThrow(() => PingPayload.Validate(payload, TenBytePayload, 0));
        }
        finally
        {
            payload.Release();
        }
    }

    [Test]
    public void Create_produces_exactly_one_mebibyte_serialized()
    {
        UnionDataList payload = PingPayload.Create(MemoryRental.Shared, OneMebibytePayload, 17);
        try
        {
            Assert.That(PingPayload.PayloadSize(payload), Is.EqualTo(OneMebibytePayload));
            Assert.DoesNotThrow(
                () => PingPayload.Validate(payload, OneMebibytePayload, 17));
        }
        finally
        {
            payload.Release();
        }
    }

    [Test]
    public void Known_answer_vector_places_the_sequence_in_little_endian_bytes()
    {
        UnionDataList payload = PingPayload.Create(
            MemoryRental.Shared,
            TenBytePayload,
            0x01020304);
        try
        {
            Assert.That(
                payload.Serialize(MemoryRental.Shared.ByteArraysPool, out IMultiRefByteArray? buffer),
                Is.True);
            try
            {
                var serialized = new byte[buffer!.Count];
                for (int i = 0; i < serialized.Length; i++)
                {
                    serialized[i] = buffer[i];
                }

                int index = 0;
                int count = ReadZigZag(serialized, ref index);
                Assert.That(count, Is.EqualTo(1));
                Assert.That(serialized[index++], Is.EqualTo((byte)UnionDataType.Array));
                int arrayLength = ReadZigZag(serialized, ref index);
                Assert.That(arrayLength, Is.EqualTo(7));
                Assert.That(
                    new[] { serialized[index], serialized[index + 1], serialized[index + 2], serialized[index + 3] },
                    Is.EqualTo(new byte[] { 0x04, 0x03, 0x02, 0x01 }));

                var sequence = new byte[4];
                Array.Copy(serialized, index, sequence, 0, 4);
                Assert.That(BitConverter.ToInt32(sequence, 0), Is.EqualTo(0x01020304));
            }
            finally
            {
                buffer!.Release();
            }

            Assert.DoesNotThrow(
                () => PingPayload.Validate(payload, TenBytePayload, 0x01020304));
        }
        finally
        {
            payload.Release();
        }
    }

    [Test]
    public void Validate_accepts_a_matching_sequence_and_pattern()
    {
        const int sequence = 123456;
        UnionDataList payload = PingPayload.Create(MemoryRental.Shared, 128, sequence);
        try
        {
            Assert.DoesNotThrow(() => PingPayload.Validate(payload, 128, sequence));
        }
        finally
        {
            payload.Release();
        }
    }

    [Test]
    public void Validate_rejects_a_corrupt_length()
    {
        UnionDataList payload = PingPayload.Create(MemoryRental.Shared, 11, 0);
        try
        {
            Assert.That(
                () => PingPayload.Validate(payload, TenBytePayload, 0),
                Throws.InvalidOperationException);
        }
        finally
        {
            payload.Release();
        }
    }

    [Test]
    public void Validate_rejects_a_corrupt_sequence()
    {
        UnionDataList payload = PingPayload.Create(MemoryRental.Shared, TenBytePayload, 2);
        try
        {
            Assert.That(
                () => PingPayload.Validate(payload, TenBytePayload, 1),
                Throws.InvalidOperationException);
        }
        finally
        {
            payload.Release();
        }
    }

    [Test]
    public void Validate_rejects_a_corrupt_pattern_byte()
    {
        UnionDataList payload = PingPayload.Create(MemoryRental.Shared, TenBytePayload, 0);
        try
        {
            var bytes = (MultiRefByteArray)payload.Elements[0].Bytes!;
            bytes[5] ^= 0xFF;

            Assert.That(
                () => PingPayload.Validate(payload, TenBytePayload, 0),
                Throws.InvalidOperationException);
        }
        finally
        {
            payload.Release();
        }
    }

    [Test]
    public void Clone_for_echo_is_an_independent_exact_size_copy()
    {
        UnionDataList source = PingPayload.Create(
            MemoryRental.Shared,
            TenBytePayload,
            0x01020304);
        UnionDataList clone;
        try
        {
            PingPayload.CloneForEcho(source, MemoryRental.Shared, out clone);
        }
        catch
        {
            source.Release();
            throw;
        }

        try
        {
            Assert.That(PingPayload.PayloadSize(clone), Is.EqualTo(TenBytePayload));

            var cloneBytes = (MultiRefByteArray)clone.Elements[0].Bytes!;
            cloneBytes[5] ^= 0xFF;

            Assert.Multiple(() =>
            {
                Assert.DoesNotThrow(
                    () => PingPayload.Validate(source, TenBytePayload, 0x01020304));
                Assert.That(
                    () => PingPayload.Validate(clone, TenBytePayload, 0x01020304),
                    Throws.InvalidOperationException);
            });
        }
        finally
        {
            clone.Release();
            source.Release();
        }
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(9)]
    [TestCase(-1)]
    public void Sizes_below_ten_are_rejected(int payloadSize)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PingPayload.Create(MemoryRental.Shared, payloadSize, 0));
    }

    [TestCase(67)]
    [TestCase(8196)]
    public void Non_convergent_sizes_are_rejected_without_acquiring_memory(int payloadSize)
    {
        var pool = new TrackingCollectablePool();
        var memory = new TrackingMemoryRental(pool);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => PingPayload.Create(memory, payloadSize, 0));

        Assert.Multiple(() =>
        {
            Assert.That(pool.Acquired, Is.Zero);
            Assert.That(pool.Released, Is.Zero);
        });
    }

    [Test]
    public void Successful_creation_balances_acquisition_and_release()
    {
        var pool = new TrackingCollectablePool();
        var memory = new TrackingMemoryRental(pool);

        UnionDataList payload = PingPayload.Create(memory, TenBytePayload, 0);
        Assert.That(pool.Acquired, Is.EqualTo(1));

        payload.Release();

        Assert.That(pool.Released, Is.EqualTo(1));
    }

    [Test]
    public void Exact_size_verification_failure_releases_the_acquired_message()
    {
        var pool = new TrackingCollectablePool
        {
            Prepare = message => message.PutLast(new UnionData(1)),
        };
        var memory = new TrackingMemoryRental(pool);

        Assert.Throws<InvalidOperationException>(
            () => PingPayload.Create(memory, TenBytePayload, 0));

        Assert.Multiple(() =>
        {
            Assert.That(pool.Acquired, Is.EqualTo(1));
            Assert.That(pool.Released, Is.EqualTo(1));
        });
    }

    [Test]
    public void Clone_for_echo_rejects_a_source_without_exactly_one_array()
    {
        var source = new UnionDataList();
        source.PutLast(new UnionData(1));
        source.PutLast(new UnionData(2));
        try
        {
            Assert.Throws<InvalidOperationException>(
                () => PingPayload.CloneForEcho(
                    source,
                    MemoryRental.Shared,
                    out _));
        }
        finally
        {
            source.Release();
        }
    }

    private static int ReadZigZag(byte[] data, ref int index)
    {
        uint raw = 0;
        int shift = 0;
        while (true)
        {
            byte current = data[index++];
            raw |= (uint)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                break;
            }

            shift += 7;
        }

        return (int)(raw >> 1) ^ -(int)(raw & 1);
    }

    private sealed class TrackingCollectablePool : ICollectablePool
    {
        private readonly List<TrackingUnionDataList> _messages = new();

        public Action<UnionDataList>? Prepare { get; set; }

        public int Acquired { get; private set; }

        public int Released { get; private set; }

        public TResource Acquire<TResource>()
            where TResource : class, ICollectableResource<TResource>, new()
        {
            if (typeof(TResource) == typeof(UnionDataList))
            {
                var message = new TrackingUnionDataList(this);
                Prepare?.Invoke(message);
                ((ICollectableResource<UnionDataList>)(object)message).Restored(new Sink());
                _messages.Add(message);
                Acquired++;
                return (TResource)(object)message;
            }

            return new TResource();
        }

        internal void OnReleased()
        {
            Released++;
        }

        private sealed class Sink : IPoolSink<UnionDataList>
        {
            public void Release(UnionDataList? resource)
            {
                if (resource is not null)
                {
                    ((ICollectableResource)resource).Collected();
                }
            }
        }
    }

    private sealed class TrackingUnionDataList : UnionDataList
    {
        private readonly TrackingCollectablePool _owner;

        public TrackingUnionDataList(TrackingCollectablePool owner)
        {
            _owner = owner;
        }

        protected override void OnCollected()
        {
            base.OnCollected();
            _owner.OnReleased();
        }
    }

    private sealed class TrackingMemoryRental : IMemoryRental
    {
        public TrackingMemoryRental(ICollectablePool collectablePool)
        {
            CollectablePool = collectablePool;
        }

        public IConcurrentPool<IMultiRefByteArray, int> ByteArraysPool =>
            MemoryRental.Shared.ByteArraysPool;

        public IConcurrentPool<IMultiRefByteArray, int> SharedByteArraysPool =>
            MemoryRental.Shared.SharedByteArraysPool;

        public ICollectablePool CollectablePool { get; }

        public IGenericConcurrentPool SmallObjectsPool => MemoryRental.Shared.SmallObjectsPool;

        public IGenericConcurrentPool BigObjectsPool => MemoryRental.Shared.BigObjectsPool;

        public IConcurrentPool<T[], int> GetArrayPool<T>() =>
            MemoryRental.Shared.GetArrayPool<T>();
    }
}
