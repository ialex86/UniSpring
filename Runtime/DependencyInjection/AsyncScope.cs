using System;
using System.Threading;
using UnityEngine;

namespace UniSpring.DependencyInjection
{
    /// <summary>An owned cancellation lifetime, optionally linked to an external owner (for example
    /// MonoBehaviour.destroyCancellationToken). Dispose on the owning thread, after invalidating the owner.
    /// Cancellation is cooperative; the token does not make running work stop instantly.</summary>
    public sealed class AsyncScope : IDisposable
    {
        private CancellationTokenSource m_Source;
        public CancellationToken Token { get; }

        public AsyncScope(CancellationToken owner = default)
        {
            m_Source = CancellationTokenSource.CreateLinkedTokenSource(owner, CancellationToken.None);
            Token = m_Source.Token;
        }

        public void Dispose()
        {
            var source = Interlocked.Exchange(ref m_Source, null);
            if (source == null)
                return;
            try { source.Cancel(); }
            finally { source.Dispose(); }
        }
    }

    /// <summary>One latest request per owner. Begin, Invalidate, Dispose and the check-and-apply of a result
    /// belong on the owner's thread. Request.IsCurrent and Token may be read on any thread. A request must be
    /// disposed by the operation which uses it, not by the operation that supersedes it.</summary>
    public sealed class LatestOperation : IDisposable
    {
        private readonly object m_Gate = new object();
        private readonly CancellationToken m_Owner;
        private Request m_Current;
        private bool m_Closed;

        public LatestOperation(CancellationToken owner = default) => m_Owner = owner;

        public Request Begin()
        {
            Request previous, current;
            lock (m_Gate)
            {
                if (m_Closed)
                    throw new ObjectDisposedException(nameof(LatestOperation));
                m_Owner.ThrowIfCancellationRequested();
                previous = m_Current;
                m_Current = current = new Request(this, m_Owner);
            }
            previous?.Cancel();
            return current;
        }

        public void Invalidate() => Clear(false);
        public void Dispose() => Clear(true);

        private void Clear(bool close)
        {
            Request previous;
            lock (m_Gate)
            {
                m_Closed |= close;
                previous = m_Current;
                m_Current = null;
            }
            previous?.Cancel();
        }

        private bool Current(Request request)
        {
            lock (m_Gate)
                return ReferenceEquals(m_Current, request) && !request.Token.IsCancellationRequested;
        }

        private void End(Request request)
        {
            lock (m_Gate)
                if (ReferenceEquals(m_Current, request))
                    m_Current = null;
        }

        public sealed class Request : IDisposable
        {
            private readonly LatestOperation m_Owner;
            private readonly CancellationTokenSource m_Source;
            private readonly object m_Gate = new object();
            private bool m_Cancelling;
            private bool m_Disposed;
            public CancellationToken Token { get; }
            public bool IsCurrent => m_Owner.Current(this);

            internal Request(LatestOperation owner, CancellationToken token)
            {
                m_Owner = owner;
                m_Source = CancellationTokenSource.CreateLinkedTokenSource(token, CancellationToken.None);
                Token = m_Source.Token;
            }

            internal void Cancel()
            {
                lock (m_Gate)
                {
                    if (m_Disposed || m_Cancelling)
                        return;
                    m_Cancelling = true;
                }
                try { m_Source.Cancel(); }
                catch (AggregateException error) { Debug.LogException(error); }
                finally
                {
                    lock (m_Gate)
                    {
                        m_Cancelling = false;
                        if (m_Disposed)
                            m_Source.Dispose();
                    }
                }
            }

            public void Dispose()
            {
                m_Owner.End(this);
                lock (m_Gate)
                {
                    if (m_Disposed)
                        return;
                    m_Disposed = true;
                    if (!m_Cancelling)
                        m_Source.Dispose();
                }
            }
        }
    }
}
