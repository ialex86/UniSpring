using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace UniSpring.DependencyInjection
{
    /// <summary>Non-blocking acquisition. Dispose the lease to release the key; not reentrant.</summary>
    public interface IKeyedLock<TKey>
    {
        Task<IDisposable> AcquireAsync(TKey key, CancellationToken cancellationToken = default);
    }

    public interface IAsyncLock
    {
        Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>Independent keys can run concurrently. Idle keys are removed; Dispose cancels waiting acquisitions,
    /// but does not revoke leases already granted. No synchronization context or worker is created.</summary>
    public sealed class KeyedLock<TKey> : IKeyedLock<TKey>, IDisposable
    {
        private sealed class Entry
        {
            public readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);
            public int References;
        }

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

        public async Task<IDisposable> AcquireAsync(TKey key, CancellationToken cancellationToken = default)
        {
            if (ReferenceEquals(key, null))
                throw new ArgumentNullException(nameof(key));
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
            }

            var acquired = false;
            try
            {
                using (linked)
                {
                    await entry.Semaphore.WaitAsync(linked.Token).ConfigureAwait(false);
                    acquired = true;
                    lock (m_Gate)
                    {
                        // Linearize grant against closure, not against the later cancellation broadcast.
                        if (m_Closed)
                            throw new OperationCanceledException(m_StopToken);
                        linked.Token.ThrowIfCancellationRequested();
                    }
                    return new Lease(this, key, entry);
                }
            }
            catch
            {
                Release(key, entry, acquired);
                throw;
            }
        }

        private void Release(TKey key, Entry entry, bool acquired)
        {
            if (acquired)
                entry.Semaphore.Release();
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
        public Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
            => m_Lock.AcquireAsync(0, cancellationToken);
        public void Dispose() => m_Lock.Dispose();
    }
}
