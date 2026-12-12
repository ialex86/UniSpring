using System;
using System.Collections.Generic;
using UniSpring.Logging;

namespace UniSpring.Caching
{
    /// <summary>
    /// An in-memory cache that keeps at most <see cref="Capacity"/> entries and drops the least recently used one
    /// when a new entry does not fit. It is what <see cref="ICacheManager"/> makes for a name without a cache bean.
    /// To choose the capacity, declare a bean derived from it:
    /// <code>
    /// [Component]
    /// public sealed class ChunkCache : MemoryCache
    /// {
    ///     public ChunkCache() : base("chunks", 64) { }
    /// }
    /// </code>
    /// <see cref="OnRemoved"/> tells when a value leaves; it runs on the thread that removed it (often a pool thread,
    /// where the result of a background call is stored), and callers may still hold the value. Keep values plain
    /// data; do not destroy Unity objects there.
    /// </summary>
    public class MemoryCache : ICache
    {
        /// <summary>The capacity of the caches the default manager makes.</summary>
        public const int DefaultCapacity = 1024;

        private readonly object m_Lock = new object();
        private readonly Dictionary<object, LinkedListNode<Entry>> m_Entries = new Dictionary<object, LinkedListNode<Entry>>();
        private readonly LinkedList<Entry> m_Order = new LinkedList<Entry>();

        public MemoryCache(string name, int capacity = DefaultCapacity)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("A cache needs a name.", nameof(name));
            if (capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(capacity), "A cache keeps at least one entry.");
            Name = name;
            Capacity = capacity;
        }

        public string Name { get; }

        /// <summary>The most entries kept at once.</summary>
        public int Capacity { get; }

        /// <summary>The entries kept now.</summary>
        public int Count
        {
            get
            {
                lock (m_Lock)
                    return m_Entries.Count;
            }
        }

        public bool TryGet(object key, out object value)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            lock (m_Lock)
            {
                LinkedListNode<Entry> node;
                if (!m_Entries.TryGetValue(key, out node))
                {
                    value = null;
                    return false;
                }
                m_Order.Remove(node);
                m_Order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        public void Put(object key, object value)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (value == null)
                throw new ArgumentNullException(nameof(value), "A cache does not keep null.");
            List<Entry> removed = null;
            lock (m_Lock)
            {
                LinkedListNode<Entry> node;
                if (m_Entries.TryGetValue(key, out node))
                {
                    m_Order.Remove(node);
                    if (!ReferenceEquals(node.Value.Value, value))
                        removed = new List<Entry> { node.Value };
                }
                node = m_Order.AddFirst(new Entry(key, value));
                m_Entries[key] = node;
                while (m_Entries.Count > Capacity)
                {
                    var last = m_Order.Last;
                    m_Order.RemoveLast();
                    m_Entries.Remove(last.Value.Key);
                    if (removed == null)
                        removed = new List<Entry>();
                    removed.Add(last.Value);
                }
            }
            Removed(removed);
        }

        public void Evict(object key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            List<Entry> removed = null;
            lock (m_Lock)
            {
                LinkedListNode<Entry> node;
                if (m_Entries.TryGetValue(key, out node))
                {
                    m_Entries.Remove(key);
                    m_Order.Remove(node);
                    removed = new List<Entry> { node.Value };
                }
            }
            Removed(removed);
        }

        public void Clear()
        {
            List<Entry> removed;
            lock (m_Lock)
            {
                removed = new List<Entry>(m_Order);
                m_Entries.Clear();
                m_Order.Clear();
            }
            Removed(removed);
        }

        /// <summary>
        /// A value left the cache: it was dropped for room, evicted, cleared or replaced by another value. Called
        /// outside the cache's lock, on the thread that removed it (not necessarily the main thread), while callers
        /// that got the value may still use it.
        /// </summary>
        protected virtual void OnRemoved(object key, object value)
        {
        }

        private void Removed(List<Entry> removed)
        {
            if (removed == null)
                return;
            foreach (var entry in removed)
            {
                try { OnRemoved(entry.Key, entry.Value); }
                catch (Exception exception)
                {
                    GameLog.Error("Caching: releasing an entry of cache '" + Name + "' failed.", exception);
                }
            }
        }

        private readonly struct Entry
        {
            public readonly object Key;
            public readonly object Value;
            public Entry(object key, object value) { Key = key; Value = value; }
        }
    }
}
