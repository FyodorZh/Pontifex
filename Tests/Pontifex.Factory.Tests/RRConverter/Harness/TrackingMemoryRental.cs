using System.Collections.Generic;
using System.Threading;
using Actuarius.Collections;
using Actuarius.Memory;
using Actuarius.Memory.Internal;

namespace Pontifex.Factory.Tests.RRConverter.Harness;

/// <summary>
/// A hand-written <see cref="IMemoryRental"/> adapter that counts collectable acquisitions and
/// releases. It is reused by the ownership tests of the converter suite: after a link clears or a
/// frame is released, every acquired resource must be dead, and a double release must not be
/// masked by re-acquisition.
/// </summary>
internal sealed class TrackingMemoryRental : IMemoryRental
{
    private readonly MemoryRental _inner = new();
    private readonly TrackingCollectablePool _collectablePool;

    public TrackingMemoryRental()
    {
        _collectablePool = new TrackingCollectablePool(_inner.CollectablePool);
    }

    /// <summary>Gets the total number of collectable acquisitions through this rental.</summary>
    public int Acquired => _collectablePool.Acquired;

    /// <summary>Gets the number of acquisitions that were released back to the pool.</summary>
    public int Released => _collectablePool.Released;

    /// <summary>Gets the number of acquired resources that are still alive.</summary>
    public int Live => _collectablePool.Live;

    /// <summary>Gets the number of reference-counter errors, such as a double release.</summary>
    public int Errors => _collectablePool.Errors;

    public IConcurrentPool<IMultiRefByteArray, int> ByteArraysPool => _inner.ByteArraysPool;

    public IConcurrentPool<IMultiRefByteArray, int> SharedByteArraysPool => _inner.SharedByteArraysPool;

    public ICollectablePool CollectablePool => _collectablePool;

    public IGenericConcurrentPool SmallObjectsPool => _inner.SmallObjectsPool;

    public IGenericConcurrentPool BigObjectsPool => _inner.BigObjectsPool;

    public IConcurrentPool<T[], int> GetArrayPool<T>() => _inner.GetArrayPool<T>();

    private sealed class TrackingCollectablePool : ICollectablePool
    {
        private readonly ICollectablePool _inner;
        private readonly HashSet<IMultiRefResource_Debug> _tracked = new();

        private int _acquired;
        private int _released;
        private int _errors;

        public TrackingCollectablePool(ICollectablePool inner)
        {
            _inner = inner;
        }

        public int Acquired => Volatile.Read(ref _acquired);

        public int Released => Volatile.Read(ref _released);

        public int Live => Acquired - Released;

        public int Errors => Volatile.Read(ref _errors);

        public TResource Acquire<TResource>() where TResource : class, ICollectableResource<TResource>, new()
        {
            TResource resource = _inner.Acquire<TResource>();
            Interlocked.Increment(ref _acquired);

            if (resource is IMultiRefResource_Debug debug && _tracked.Add(debug))
            {
                debug.RefCount.Updated += OnRefCountUpdated;
                debug.RefCount.Error += OnRefCountError;
            }

            return resource;
        }

        private void OnRefCountUpdated(int refCount)
        {
            if (refCount == 0)
            {
                Interlocked.Increment(ref _released);
            }
        }

        private void OnRefCountError(RefCounterErrorEvent error, int refCount)
        {
            Interlocked.Increment(ref _errors);
        }
    }
}
