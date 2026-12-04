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
        private readonly Dictionary<string, Queue<SerialWork>> m_Lanes =
            new Dictionary<string, Queue<SerialWork>>(StringComparer.Ordinal);
        private readonly int m_MainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;

        public bool IsMainThread => System.Threading.Thread.CurrentThread.ManagedThreadId == m_MainThread;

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

        /// <summary>A named FIFO. Only its head enters the pool, so a waiting lane occupies no worker.</summary>
        public void SubmitSerial(string queue, IPoolWork work, Pending pending, BackgroundPriority priority)
        {
            if (string.IsNullOrWhiteSpace(queue))
                throw new ArgumentException("A queue name is required.", nameof(queue));
            SerialWork head = null;
            bool rejected = false;
            lock (m_Gate)
            {
                if (m_Stopping || Pool.IsStopped)
                    rejected = true;
                else
                {
                    if (!m_Lanes.TryGetValue(queue, out var lane))
                        m_Lanes.Add(queue, lane = new Queue<SerialWork>());
                    var item = new SerialWork(this, queue, work, priority);
                    m_Active.Add(pending);
                    lane.Enqueue(item);
                    if (lane.Count == 1)
                    {
                        if (Inline)
                            head = item;
                        else if (!Pool.TryEnqueue(item, priority))
                        {
                            m_Lanes.Remove(queue);
                            rejected = true;
                        }
                    }
                }
            }
            if (rejected)
                work.Dropped();
            else
                head?.Run(0);
        }

        private SerialWork Advance(SerialWork finished)
        {
            Queue<SerialWork> refused = null;
            lock (m_Gate)
            {
                if (!m_Lanes.TryGetValue(finished.Queue, out var lane))
                    return null;
                if (!ReferenceEquals(lane.Peek(), finished))
                    return null;
                lane.Dequeue();
                if (lane.Count == 0)
                    m_Lanes.Remove(finished.Queue);
                else
                {
                    var next = lane.Peek();
                    if (!m_Stopping && Inline && !Pool.IsStopped)
                        return next;
                    if (!m_Stopping && Pool.TryEnqueue(next, next.Priority))
                        return null;
                    m_Lanes.Remove(finished.Queue);
                    refused = lane;
                }
            }
            if (refused != null)
                foreach (var item in refused)
                    item.Work.Dropped();
            return null;
        }

        private sealed class SerialWork : IPoolWork
        {
            private readonly BackgroundShared m_Owner;
            public readonly string Queue;
            public readonly IPoolWork Work;
            public readonly BackgroundPriority Priority;

            public SerialWork(BackgroundShared owner, string queue, IPoolWork work, BackgroundPriority priority)
            {
                m_Owner = owner;
                Queue = queue;
                Work = work;
                Priority = priority;
            }

            public void Run(int worker)
            {
                // Iterative drain in inline mode, including work submitted reentrantly by a body.
                for (var item = this; item != null; item = m_Owner.Advance(item))
                {
                    try { item.Work.Run(worker); }
                    catch (Exception error)
                    {
                        // IPoolWork implementations normally handle their own exceptions.
                        GameLog.Error("Background: sequential work failed.", error);
                    }
                }
            }

            public void Dropped()
            {
                Work.Dropped();
                var next = m_Owner.Advance(this);
                next?.Run(0);
            }
        }

        /// <summary>Closes both admission and delivery before any shutdown wait or user release hook.</summary>
        public void Stop()
        {
            Pending[] active;
            var waiting = new List<IPoolWork>();
            lock (m_Gate)
            {
                if (m_Stopping)
                    return;
                m_Stopping = true;
                foreach (var lane in m_Lanes.Values)
                {
                    // The head is owned by the pool or the inline caller; never race its Run/Dropped.
                    lane.Dequeue();
                    foreach (var item in lane)
                        waiting.Add(item.Work);
                }
                m_Lanes.Clear();
                Pending queued;
                while (m_Delivery.TryDequeue(out queued))
                    m_Active.Add(queued);
                active = new Pending[m_Active.Count];
                m_Active.CopyTo(active);
                m_Active.Clear();
            }
            foreach (var pending in active)
                pending.CancelForStop();
            foreach (var work in waiting)
                work.Dropped();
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
