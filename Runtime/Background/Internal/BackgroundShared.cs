using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Collections.Generic;
using UniSpring.DependencyInjection;
using UniSpring.Logging;

namespace UniSpring.Background.Internal
{
    /// <summary>
    /// What the scheduler and the [Async] advice share: the pool and the results waiting to be delivered on the
    /// main thread. A bean without dependencies, so the advice can have it while the container still warms up.
    /// </summary>
    [Component]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class BackgroundShared
    {
        private readonly ConcurrentQueue<Pending> m_Delivery = new ConcurrentQueue<Pending>();
        private readonly object m_Gate = new object();
        private readonly HashSet<Pending> m_Active = new HashSet<Pending>();
        private volatile bool m_Stopping;

        public BackgroundShared()
        {
            Pool = new WorkerPool(Environment.ProcessorCount);
        }

        public WorkerPool Pool { get; }

        /// <summary>Inline mode: an [Async] body runs on the calling thread.</summary>
        public volatile bool Inline;

        public bool IsStopping => m_Stopping;

        internal int DeliveryCount => m_Delivery.Count;
        internal bool HasDelivery => !m_Delivery.IsEmpty;
        internal int PendingCount { get { lock (m_Gate) return m_Active.Count; } }

        /// <summary>Admission and pool enqueue share a gate with Stop; no body is admitted after it closes.</summary>
        public bool Admit(IPoolWork call, Pending pending, BackgroundPriority priority, out bool inline)
        {
            lock (m_Gate)
            {
                inline = Inline;
                if (m_Stopping)
                    return false;
                if (!inline && !Pool.TryEnqueue(call, priority))
                    return false;
                m_Active.Add(pending);
                return true;
            }
        }

        /// <summary>Closes both admission and delivery before any shutdown wait or user release hook.</summary>
        public void Stop()
        {
            Pending[] active;
            lock (m_Gate)
            {
                if (m_Stopping)
                    return;
                m_Stopping = true;
                Pending queued;
                while (m_Delivery.TryDequeue(out queued))
                    m_Active.Add(queued);
                active = new Pending[m_Active.Count];
                m_Active.CopyTo(active);
                m_Active.Clear();
            }
            foreach (var pending in active)
                pending.CancelForStop();
        }

        /// <summary>Any thread: the result has something to call on the main thread.</summary>
        public bool Deliver(Pending pending)
        {
            lock (m_Gate)
            {
                if (m_Stopping)
                    return false;
                m_Delivery.Enqueue(pending);
                return true;
            }
        }

        public void Finished(Pending pending)
        {
            lock (m_Gate)
                m_Active.Remove(pending);
        }

        /// <summary>
        /// Main thread: calls what waits for the results that ended, within <paramref name="budgetTicks"/> of
        /// stopwatch time (below zero: all of them). At least one is delivered every call, so delivery never stops;
        /// the rest wait for the next frame.
        /// </summary>
        public void Deliver(long budgetTicks = -1)
        {
            if (m_Delivery.IsEmpty || m_Stopping)
                return;
            var started = Stopwatch.GetTimestamp();
            var delivered = 0;
            Pending pending;
            var available = m_Delivery.Count;
            while (delivered < available && !m_Stopping &&
                   (budgetTicks < 0 || delivered == 0 || Stopwatch.GetTimestamp() - started < budgetTicks) &&
                   m_Delivery.TryDequeue(out pending))
            {
                delivered++;
                try
                {
                    pending.Deliver();
                }
                catch (Exception exception)
                {
                    GameLog.Error("Background: a callback of an [Async] result failed.", exception);
                }
            }
        }
    }
}
