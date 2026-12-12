using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using UniSpring.DependencyInjection;


namespace UniSpring.Caching
{
    /// <summary>
    /// What the two caching advices share: the calls running under <see cref="CacheableAttribute.Sync"/> (one per
    /// cache, key and result type) and an eviction count per cache. A result is stored only when no eviction of its
    /// cache happened while it was being made, and an eviction ends the sharing of the calls it concerns.
    /// </summary>
    [Component]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class CacheFlights
    {
        private readonly ConcurrentDictionary<ICache, long> m_Epochs = new ConcurrentDictionary<ICache, long>(Identity.Instance);
        private readonly ConcurrentDictionary<Flight, Entry> m_Flights = new ConcurrentDictionary<Flight, Entry>();

        /// <summary>How many evictions <paramref name="cache"/> has had.</summary>
        public long Epoch(ICache cache)
        {
            long epoch;
            return m_Epochs.TryGetValue(cache, out epoch) ? epoch : 0L;
        }

        /// <summary>The key (null: every key) of <paramref name="cache"/> was evicted.</summary>
        public void Evicted(ICache cache, object key)
        {
            m_Epochs.AddOrUpdate(cache, 1L, (_, epoch) => epoch + 1L);
            foreach (var pair in m_Flights)
            {
                if (pair.Key.Concerns(cache, key))
                    Leave(pair.Key, pair.Value);
            }
        }

        /// <summary>The running call for <paramref name="flight"/>; <paramref name="mine"/> when this caller just made it.</summary>
        public Entry Enter(Flight flight, out bool mine)
        {
            var made = new Entry(Thread.CurrentThread.ManagedThreadId);
            var entry = m_Flights.GetOrAdd(flight, made);
            mine = ReferenceEquals(entry, made);
            return entry;
        }

        /// <summary>The call is over (or evicted): later callers start their own.</summary>
        public void Leave(Flight flight, Entry entry)
            => ((ICollection<KeyValuePair<Flight, Entry>>)m_Flights).Remove(new KeyValuePair<Flight, Entry>(flight, entry));

        internal int Running => m_Flights.Count;

        internal sealed class Entry
        {
            public readonly int Owner;
            public readonly object Gate = new object();
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public bool Started;
            public object Running;
            public Exception Failure;
            public Entry(int owner) { Owner = owner; }
        }

        internal readonly struct Flight : IEquatable<Flight>
        {
            private readonly ICache m_Cache;
            private readonly object m_Key;
            private readonly object m_Shape;

            public Flight(ICache cache, object key, object shape) { m_Cache = cache; m_Key = key; m_Shape = shape; }

            public bool Concerns(ICache cache, object key) => ReferenceEquals(m_Cache, cache) && (key == null || Equals(m_Key, key));

            public bool Equals(Flight other) => ReferenceEquals(m_Cache, other.m_Cache) &&
                ReferenceEquals(m_Shape, other.m_Shape) && Equals(m_Key, other.m_Key);

            public override bool Equals(object obj) => obj is Flight other && Equals(other);

            public override int GetHashCode() => unchecked(RuntimeHelpers.GetHashCode(m_Cache) * 397 ^ m_Key.GetHashCode());
        }

        private sealed class Identity : IEqualityComparer<ICache>
        {
            public static readonly Identity Instance = new Identity();
            public bool Equals(ICache a, ICache b) => ReferenceEquals(a, b);
            public int GetHashCode(ICache cache) => RuntimeHelpers.GetHashCode(cache);
        }
    }
}
