using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

namespace UniSpring.DependencyInjection
{
    /// <summary>Non-blocking acquisition. Dispose the lease to release the key; not reentrant.</summary>
    public interface IKeyedLock<TKey>
    {
        Task<IDisposable> AcquireAsync(TKey key, CancellationToken cancellationToken = default, int timeoutMilliseconds = -1);
        LockSnapshot<TKey>[] Snapshot();
    }

    public interface IAsyncLock
    {
        Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default, int timeoutMilliseconds = -1);
        LockSnapshot<int>[] Snapshot();
    }

    /// <summary>Point-in-time observation; the thread is the grant thread, not an async ownership identity.</summary>
    public readonly struct LockSnapshot<TKey>
    {
        public readonly TKey Key;
        public readonly bool Held;
        public readonly int OwnerThread;
        public readonly int Waiting;
        public readonly double HeldMilliseconds;
        public readonly double OldestWaitMilliseconds;
        internal LockSnapshot(TKey key, bool held, int ownerThread, int waiting, double heldMs, double waitMs)
        { Key = key; Held = held; OwnerThread = ownerThread; Waiting = waiting; HeldMilliseconds = heldMs; OldestWaitMilliseconds = waitMs; }
    }

    /// <summary>Independent keys can run concurrently. Idle keys are removed; Dispose cancels waiting acquisitions,
    /// but does not revoke leases already granted. No synchronization context or worker is created.</summary>
    public sealed class KeyedLock<TKey> : IKeyedLock<TKey>, IDisposable
    {
        private sealed class Entry
        {
            public readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);
            public int References;
            public bool Held;
            public long HeldSince;
            public int OwnerThread;
            public readonly List<Waiter> Waiting = new List<Waiter>();
        }

        private sealed class Waiter { public readonly long Started = Stopwatch.GetTimestamp(); }

        private readonly object m_Gate = new object();
        private readonly Dictionary<TKey, Entry> m_Entries;
        private readonly CancellationTokenSource m_Stop = new CancellationTokenSource();
        private readonly CancellationToken m_StopToken;
        private bool m_Closed;
        private bool m_Cancelled;

        public KeyedLock(IEqualityComparer<TKey> comparer = null)
        {
            m_Entries = new Dictionary<TKey, Entry>(comparer);
            m_StopToken = m_Stop.Token;
        }

        public async Task<IDisposable> AcquireAsync(TKey key, CancellationToken cancellationToken = default, int timeoutMilliseconds = -1)
        {
            if (ReferenceEquals(key, null))
                throw new ArgumentNullException(nameof(key));
            if (timeoutMilliseconds < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            var requested = new Waiter();
            Entry entry;
            CancellationTokenSource linked;
            lock (m_Gate)
            {
                if (m_Closed)
                    throw new ObjectDisposedException(nameof(KeyedLock<TKey>));
                cancellationToken.ThrowIfCancellationRequested();
                if (!m_Entries.TryGetValue(key, out entry))
                    m_Entries.Add(key, entry = new Entry());
                try { linked = CancellationTokenSource.CreateLinkedTokenSource(m_StopToken, cancellationToken); }
                catch
                {
                    if (entry.References == 0)
                    {
                        m_Entries.Remove(key);
                        entry.Semaphore.Dispose();
                    }
                    throw;
                }
                entry.References++;
                entry.Waiting.Add(requested);
            }

            var acquired = false;
            try
            {
                using (linked)
                {
                    if (!await entry.Semaphore.WaitAsync(timeoutMilliseconds, linked.Token).ConfigureAwait(false))
                        throw new TimeoutException("Timed out waiting for a UniSpring lock.");
                    acquired = true;
                    lock (m_Gate)
                    {
                        // Linearize grant against closure, not against the later cancellation broadcast.
                        if (m_Closed)
                            throw new OperationCanceledException(m_StopToken);
                        linked.Token.ThrowIfCancellationRequested();
                        entry.Waiting.Remove(requested);
                        entry.Held = true;
                        entry.HeldSince = Stopwatch.GetTimestamp();
                        entry.OwnerThread = Thread.CurrentThread.ManagedThreadId;
                    }
                    return new Lease(this, key, entry);
                }
            }
            catch
            {
                lock (m_Gate) entry.Waiting.Remove(requested);
                Release(key, entry, acquired);
                throw;
            }
        }

        private void Release(TKey key, Entry entry, bool acquired)
        {
            if (acquired)
            {
                lock (m_Gate)
                {
                    entry.Held = false;
                    entry.OwnerThread = 0;
                }
                entry.Semaphore.Release();
            }
            lock (m_Gate)
            {
                if (--entry.References == 0)
                {
                    m_Entries.Remove(key);
                    entry.Semaphore.Dispose();
                }
                if (m_Cancelled && m_Entries.Count == 0)
                    m_Stop.Dispose();
            }
        }

        /// <summary>Sample these periodically for long holds and waits; no logging or user callbacks under the gate.</summary>
        public LockSnapshot<TKey>[] Snapshot()
        {
            lock (m_Gate)
            {
                var now = Stopwatch.GetTimestamp();
                var result = new LockSnapshot<TKey>[m_Entries.Count];
                var index = 0;
                foreach (var pair in m_Entries)
                {
                    var entry = pair.Value;
                    result[index++] = new LockSnapshot<TKey>(pair.Key, entry.Held, entry.OwnerThread, entry.Waiting.Count,
                        entry.Held ? Milliseconds(now - entry.HeldSince) : 0,
                        entry.Waiting.Count == 0 ? 0 : Milliseconds(now - entry.Waiting[0].Started));
                }
                return result;
            }
        }
        private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        public void Dispose()
        {
            lock (m_Gate)
            {
                if (m_Closed)
                    return;
                m_Closed = true;
            }
            try { m_Stop.Cancel(); }
            finally
            {
                lock (m_Gate)
                {
                    m_Cancelled = true;
                    if (m_Entries.Count == 0)
                        m_Stop.Dispose();
                }
            }
        }

        private sealed class Lease : IDisposable
        {
            private KeyedLock<TKey> m_Owner;
            private readonly TKey m_Key;
            private readonly Entry m_Entry;

            public Lease(KeyedLock<TKey> owner, TKey key, Entry entry)
            {
                m_Owner = owner;
                m_Key = key;
                m_Entry = entry;
            }

            public void Dispose() => Interlocked.Exchange(ref m_Owner, null)?.Release(m_Key, m_Entry, true);
        }
    }

    public sealed class AsyncLock : IAsyncLock, IDisposable
    {
        private readonly KeyedLock<int> m_Lock = new KeyedLock<int>();
        public Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default, int timeoutMilliseconds = -1)
            => m_Lock.AcquireAsync(0, cancellationToken, timeoutMilliseconds);
        public LockSnapshot<int>[] Snapshot() => m_Lock.Snapshot();
        public void Dispose() => m_Lock.Dispose();
    }
}
