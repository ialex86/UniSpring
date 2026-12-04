using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace UniSpring.DependencyInjection
{
    /// <summary>Local typed subscriptions by key, not another application event bus. Publish is synchronous
    /// on the caller's thread, in registration order. A snapshot already taken may still be delivered after
    /// unsubscribe. Listener failures are isolated; user callbacks never run under the collection lock.</summary>
    public sealed class KeyedSubscriptions<TKey, TValue> : IDisposable
    {
        private readonly object m_Gate = new object();
        private readonly Dictionary<TKey, Subscription[]> m_Routes;
        private bool m_Closed;

        public KeyedSubscriptions(IEqualityComparer<TKey> comparer = null)
            => m_Routes = new Dictionary<TKey, Subscription[]>(comparer);

        public IDisposable Subscribe(TKey key, Action<TValue> listener)
        {
            if (listener == null)
                throw new ArgumentNullException(nameof(listener));
            lock (m_Gate)
            {
                if (m_Closed)
                    throw new ObjectDisposedException(nameof(KeyedSubscriptions<TKey, TValue>));
                if (!m_Routes.TryGetValue(key, out var route)) route = Array.Empty<Subscription>();
                var subscription = new Subscription(this, key, listener);
                var next = new Subscription[route.Length + 1];
                Array.Copy(route, next, route.Length);
                next[route.Length] = subscription;
                m_Routes[key] = next;
                return subscription;
            }
        }

        public void Publish(TKey key, TValue value)
        {
            Subscription[] snapshot;
            lock (m_Gate)
            {
                if (!m_Routes.TryGetValue(key, out snapshot))
                    return;
            }
            foreach (var subscription in snapshot)
            {
                var listener = subscription.Listener;
                if (listener == null)
                    continue;
                try { listener(value); }
                catch (Exception error) { Debug.LogException(error); }
            }
        }

        private void Remove(TKey key, Subscription subscription)
        {
            lock (m_Gate)
            {
                if (!m_Routes.TryGetValue(key, out var route)) return;
                var index = Array.IndexOf(route, subscription);
                if (index < 0) return;
                if (route.Length == 1) { m_Routes.Remove(key); return; }
                var next = new Subscription[route.Length - 1];
                Array.Copy(route, 0, next, 0, index);
                Array.Copy(route, index + 1, next, index, next.Length - index);
                m_Routes[key] = next;
            }
        }

        public void Dispose()
        {
            lock (m_Gate)
            {
                if (m_Closed)
                    return;
                m_Closed = true;
                foreach (var route in m_Routes.Values)
                    foreach (var subscription in route)
                        subscription.Detach();
                m_Routes.Clear();
            }
        }

        private sealed class Subscription : IDisposable
        {
            private KeyedSubscriptions<TKey, TValue> m_Owner;
            private readonly TKey m_Key;
            private Action<TValue> m_Listener;
            public Action<TValue> Listener => Volatile.Read(ref m_Listener);

            public Subscription(KeyedSubscriptions<TKey, TValue> owner, TKey key, Action<TValue> listener)
            {
                m_Owner = owner;
                m_Key = key;
                m_Listener = listener;
            }

            public void Detach()
            {
                Interlocked.Exchange(ref m_Listener, null);
                Interlocked.Exchange(ref m_Owner, null);
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref m_Listener, null);
                Interlocked.Exchange(ref m_Owner, null)?.Remove(m_Key, this);
            }
        }
    }

    /// <summary>Owns subscription tokens (including IEventPublisher.Subscribe tokens). Dispose in reverse
    /// registration order; an added token after disposal is disposed immediately.</summary>
    public sealed class SubscriptionScope : IDisposable
    {
        private readonly object m_Gate = new object();
        private List<IDisposable> m_Tokens = new List<IDisposable>();

        public T Add<T>(T subscription) where T : IDisposable
        {
            if (ReferenceEquals(subscription, null))
                throw new ArgumentNullException(nameof(subscription));
            lock (m_Gate)
            {
                if (m_Tokens != null)
                {
                    m_Tokens.Add(subscription);
                    return subscription;
                }
            }
            subscription.Dispose();
            return subscription;
        }

        public void Dispose()
        {
            List<IDisposable> tokens;
            lock (m_Gate)
            {
                tokens = m_Tokens;
                m_Tokens = null;
            }
            if (tokens == null)
                return;
            List<Exception> failures = null;
            for (var index = tokens.Count - 1; index >= 0; index--)
            {
                try { tokens[index].Dispose(); }
                catch (Exception error) { (failures ?? (failures = new List<Exception>())).Add(error); }
            }
            if (failures != null)
                throw new AggregateException(failures);
        }
    }
}
