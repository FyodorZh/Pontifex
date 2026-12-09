using Actuarius.Memory;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Harness;

public sealed class TrackingMemoryRental : IMemoryRental
{
    public TrackingMemoryRental()
    {
        CollectablePool = new TrackingCollectablePool();
    }

    public IConcurrentPool<IMultiRefByteArray, int> ByteArraysPool =>
        MemoryRental.Shared.ByteArraysPool;

    public IConcurrentPool<IMultiRefByteArray, int> SharedByteArraysPool =>
        MemoryRental.Shared.SharedByteArraysPool;

    public ICollectablePool CollectablePool { get; }

    public IGenericConcurrentPool SmallObjectsPool => MemoryRental.Shared.SmallObjectsPool;

    public IGenericConcurrentPool BigObjectsPool => MemoryRental.Shared.BigObjectsPool;

    public int Acquired => ((TrackingCollectablePool)CollectablePool).Acquired;

    public int Released => ((TrackingCollectablePool)CollectablePool).Released;

    public IConcurrentPool<T[], int> GetArrayPool<T>() =>
        MemoryRental.Shared.GetArrayPool<T>();

    private sealed class TrackingCollectablePool : ICollectablePool
    {
        private readonly List<TrackingUnionDataList> _messages = new();

        public int Acquired { get; private set; }

        public int Released { get; private set; }

        public TResource Acquire<TResource>()
            where TResource : class, ICollectableResource<TResource>, new()
        {
            if (typeof(TResource) == typeof(UnionDataList))
            {
                var message = new TrackingUnionDataList(this);
                ((ICollectableResource<UnionDataList>)(object)message).Restored(new Sink());
                _messages.Add(message);
                Acquired++;
                return (TResource)(object)message;
            }

            return new TResource();
        }

        private void OnReleased()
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
    }
}
