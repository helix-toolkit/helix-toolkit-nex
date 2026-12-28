using System.Collections;

namespace HelixToolkit.Nex;

/// <summary>
/// A generic object pool implementation that manages reusable objects with generational handles.
/// </summary>
/// <typeparam name="ObjectType">The type used for handle creation (marker type).</typeparam>
/// <typeparam name="ImplObjectType">The actual implementation type of objects stored in the pool.</typeparam>
/// <remarks>
/// This pool uses a free-list algorithm for efficient allocation and deallocation of objects.
/// Each object is associated with a generation number to prevent the ABA problem and ensure handle validity.
/// <para>
/// Creating, destroying and getting objects by handle is thread-safe. Enumerating the pool, <see cref="Objects"/>,
/// references returned by <c>GetRef</c> and <see cref="Clear"/> are not. Use <see cref="GetSnapshot"/> to go
/// through the objects while other threads use the pool.
/// </para>
/// </remarks>
public sealed class Pool<ObjectType, ImplObjectType> : IEnumerable<ImplObjectType>, IDisposable
    where ObjectType : new()
{
    private const uint32_t ListEndSentinel = 0xFFFFFFFF; // Sentinel value to indicate the end of the list

    /// <summary>
    /// Represents an entry in the object pool containing the object and metadata.
    /// </summary>
    /// <param name="obj">The object instance stored in this entry.</param>
    public struct PoolEntry(ImplObjectType obj)
    {
        /// <summary>
        /// The generation number for this entry, used to detect stale handles.
        /// </summary>
        public volatile uint32_t Gen = 1;

        /// <summary>
        /// Index of the next free object in the free list, or <see cref="ListEndSentinel"/> if none.
        /// </summary>
        public uint32_t NextFree = ListEndSentinel; // Index of the next free object in the pool

        /// <summary>
        /// Indicates whether this entry contains a live object (not freed).
        /// </summary>
        public bool IsAlive = true;

        /// <summary>
        /// The actual object stored in this pool entry.
        /// </summary>
        public ImplObjectType? Obj = obj; // The actual object in the pool
    }

    /// <summary>
    /// Guards the slots and the free list. Never held while an object is disposed: that may wait for
    /// locks whose owners use the pool.
    /// </summary>
    private readonly Lock _lock = new();
    private uint32_t _freeListHead = ListEndSentinel;
    private bool _disposedValue;

    /// <summary>
    /// Gets the current number of active (non-freed) objects in the pool.
    /// </summary>
    public int32_t Count { private set; get; }

    /// <summary>
    /// Gets the index of the last object in the pool. This is useful for iterating over all objects, including freed ones.
    /// </summary>
    public int32_t LastObjectIndex { private set; get; } = -1;

    private readonly FastList<PoolEntry> _objects = new(128); // Initial capacity of 128

    /// <summary>
    /// Gets a read-only view of all pool entries (both active and freed).
    /// </summary>
    public IReadOnlyList<PoolEntry> Objects => _objects;

    /// <summary>
    /// Creates a new object in the pool and returns a handle to it.
    /// </summary>
    /// <param name="obj">The object to add to the pool.</param>
    /// <returns>A <see cref="Handle{T}"/> that can be used to retrieve or destroy the object.</returns>
    public Handle<ObjectType> Create(in ImplObjectType obj)
    {
        lock (_lock)
        {
            int idx;
            if (_freeListHead != ListEndSentinel)
            {
                // Reuse a freed entry from the free list
                idx = (int32_t)_freeListHead;
                ref var entry = ref _objects.At(idx);
                _freeListHead = entry.NextFree;
                entry.Obj = obj;
                entry.IsAlive = true;
            }
            else
            {
                idx = _objects.Count;
                _objects.Add(new PoolEntry(obj));
            }
            ++Count;
            LastObjectIndex = Math.Max(LastObjectIndex, idx);
            return new Handle<ObjectType>((uint32_t)idx, _objects.At(idx).Gen);
        }
    }

    /// <summary>
    /// Destroys an object in the pool and resets the handle.
    /// </summary>
    /// <param name="handle">Reference to the handle to destroy. Will be set to an empty handle after destruction.</param>
    public void Destroy(ref Handle<ObjectType> handle)
    {
        Destroy(handle);
        handle = new Handle<ObjectType>(); // Reset the handle after destruction
    }

    /// <summary>
    /// Destroys an object in the pool identified by the handle. The handle is already invalid when the
    /// object is disposed.
    /// </summary>
    /// <param name="handle">The handle to the object to destroy.</param>
    /// <exception cref="ArgumentException">Thrown if the handle is invalid or has an incorrect generation.</exception>
    public void Destroy(Handle<ObjectType> handle)
    {
        if (handle.Empty)
        {
            return;
        }
        int32_t idx = (int32_t)handle.Index;
        ImplObjectType? obj;
        lock (_lock)
        {
            if (idx < 0 || idx >= _objects.Count || _objects.At(idx).Gen != handle.Gen)
            {
                throw new ArgumentException("Invalid handle for destruction.");
            }
            ref var entry = ref _objects.At(idx);
            obj = entry.Obj;
            // Before the slot changes, Get relies on it
            entry.Gen = Interlocked.Increment(ref entry.Gen);
            entry.Obj = default; // Clear the object reference
            entry.IsAlive = false;
            entry.NextFree = _freeListHead;
            _freeListHead = (uint32_t)idx;
            --Count;
            if (idx == LastObjectIndex)
            {
                LastObjectIndex = -1;
                for (int32_t i = idx - 1; i >= 0; i--)
                {
                    if (_objects.At(i).IsAlive)
                    {
                        LastObjectIndex = i;
                        break;
                    }
                }
            }
        }
        if (obj is IDisposable disposableObj)
        {
            disposableObj.Dispose(); // Dispose the object if it implements IDisposable
        }
    }

    /// <summary>
    /// Retrieves the object associated with the given handle.
    /// </summary>
    /// <param name="handle">The handle to the object.</param>
    /// <returns>The object, or null if not found.</returns>
    /// <exception cref="ArgumentException">Thrown if the handle is invalid or has an incorrect generation.</exception>
    public ImplObjectType? Get(in Handle<ObjectType> handle)
    {
        if (handle.Empty)
        {
            return default;
        }
        int32_t idx = (int32_t)handle.Index;
        if (idx < 0 || idx >= _objects.Count)
        {
            return default;
        }
        ref var entry = ref _objects.At(idx);
        if (entry.Gen != handle.Gen)
        {
            return default;
        }
        var obj = entry.Obj;
        // Another thread may have reused the slot since the first check
        Volatile.ReadBarrier();
        return entry.Gen == handle.Gen ? obj : default;
    }

    /// <summary>
    /// Copies the objects of the first slots, indexed like their handles. Free slots are empty.
    /// </summary>
    /// <param name="maxCount">The maximum number of slots to copy.</param>
    public ImplObjectType?[] GetSnapshot(int32_t maxCount = int32_t.MaxValue)
    {
        lock (_lock)
        {
            var objects = new ImplObjectType?[Math.Min(_objects.Count, maxCount)];
            for (var i = 0; i < objects.Length; ++i)
            {
                objects[i] = _objects.At(i).Obj;
            }
            return objects;
        }
    }

    /// <summary>
    /// Retrieves a reference to an object associated with the specified handle.
    /// </summary>
    /// <param name="handle">The handle representing the object to retrieve. The handle must not be empty and must refer to a valid object.</param>
    /// <returns>A reference to the object associated with the specified handle.</returns>
    /// <exception cref="ArgumentException">Thrown if the <paramref name="handle"/> is empty, refers to an invalid object, or does not match the expected
    /// generation.</exception>
    public ref ImplObjectType GetRef(in Handle<ObjectType> handle)
    {
        if (handle.Empty)
        {
            throw new ArgumentException("Invalid handle for retrieval.");
        }
        int32_t idx = (int32_t)handle.Index;
        if (idx < 0 || idx >= _objects.Count || _objects.At(idx).Gen != handle.Gen)
        {
            throw new ArgumentException("Invalid handle for retrieval.");
        }
        return ref _objects.At(idx).Obj!;
    }

    /// <summary>
    /// Checks if a given handle is valid and corresponds to an active object in the pool.
    /// </summary>
    /// <param name="handle"></param>
    /// <returns></returns>
    public bool Has(in Handle<ObjectType> handle)
    {
        if (handle.Empty)
        {
            return false;
        }
        var idx = (int32_t)handle.Index;
        if (idx < 0 || idx >= _objects.Count)
        {
            return false;
        }
        ref var entry = ref _objects.At(idx);
        return entry.Gen == handle.Gen && entry.IsAlive;
    }

    /// <summary>
    /// Gets a handle for an object at a specific index in the pool.
    /// </summary>
    /// <param name="index">The index of the object in the pool.</param>
    /// <returns>A <see cref="Handle{T}"/> for the object at the specified index.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the index is out of range.</exception>
    public Handle<ObjectType> GetHandle(int32_t index)
    {
        if (index < 0 || index >= _objects.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "Index out of range.");
        }
        ref var entry = ref _objects.At(index);
        return new Handle<ObjectType>((uint32_t)index, entry.Gen);
    }

    /// <summary>
    /// Finds an object in the pool and returns its handle.
    /// </summary>
    /// <param name="obj">The object to find.</param>
    /// <returns>A <see cref="Handle{T}"/> for the object, or an empty handle if not found.</returns>
    public Handle<ObjectType> FindObject(in ImplObjectType obj)
    {
        for (int32_t i = 0; i < _objects.Count; i++)
        {
            ref var entry = ref _objects.At(i);
            if (entry.IsAlive && EqualityComparer<ImplObjectType>.Default.Equals(entry.Obj!, obj))
            {
                return new Handle<ObjectType>((uint32_t)i, entry.Gen);
            }
        }
        return new Handle<ObjectType>();
    }

    /// <summary>
    /// Clears all objects from the pool.
    /// </summary>
    public void Clear()
    {
        for (int32_t i = 0; i < _objects.Count; i++)
        {
            ref var entry = ref _objects.At(i);
            if (entry.Obj is IDisposable disposableObj)
            {
                disposableObj.Dispose(); // Dispose the object if it implements IDisposable
            }
            entry.IsAlive = false;
            entry.Gen = Interlocked.Increment(ref entry.Gen);
            entry.Obj = default; // Clear the object reference
        }
        _objects.Clear();
        _freeListHead = ListEndSentinel;
        Count = 0;
        LastObjectIndex = -1;
    }

    // Add these methods to implement IEnumerable<ImplObjectType> and IEnumerable
    public Enumerator GetEnumerator()
    {
        return new(this);
    }

    IEnumerator<ImplObjectType> IEnumerable<ImplObjectType>.GetEnumerator()
    {
        return GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public ref ImplObjectType GetRef(int index)
    {
        if (index < 0 || index >= _objects.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "Index out of range.");
        }
        return ref _objects.At(index).Obj!;
    }

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                Clear();
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~Pool()
    // {
    //     // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
    //     Dispose(disposing: false);
    // }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public struct Enumerator : IEnumerator<ImplObjectType>, IDisposable, IEnumerator
    {
        private readonly Pool<ObjectType, ImplObjectType> _list;
        private int _index;
        private ImplObjectType _current;

        internal Enumerator(Pool<ObjectType, ImplObjectType> list)
        {
            _list = list;
            _index = 0;
            _current = default!;
        }

        public void Dispose() { }

        public bool MoveNext()
        {
            var list = _list;
            var totalCount = list._objects.Count;
            while (_index < totalCount)
            {
                ref var entry = ref list._objects.At(_index);
                _index++;
                if (entry.IsAlive)
                {
                    _current = entry.Obj!;
                    return true;
                }
            }
            return MoveNextRare();
        }

        private bool MoveNextRare()
        {
            _index = _list._objects.Count + 1;
            _current = default!;
            return false;
        }

        public ImplObjectType Current => _current;

        object IEnumerator.Current => Current!;

        void IEnumerator.Reset()
        {
            _index = 0;
            _current = default!;
        }
    }
}
