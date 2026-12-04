using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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
        private readonly Dictionary<string, Lane> m_Lanes = new Dictionary<string, Lane>(StringComparer.Ordinal);
        private readonly int m_MainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;

        private long m_MainCompleted, m_MainSlow, m_MainMax, m_MainTotal;
        private double m_SlowCallbackMilliseconds;
        public double SlowCallbackMilliseconds
        {
            get { lock (m_Gate) return m_SlowCallbackMilliseconds; }
            set
            {
                if (value < 0 || double.IsNaN(value) || double.IsInfinity(value)) throw new ArgumentOutOfRangeException(nameof(value));
                lock (m_Gate) m_SlowCallbackMilliseconds = value;
            }
        }
        public MainThreadStat MainThreadStats
        {
            get { lock (m_Gate) return new MainThreadStat(m_MainCompleted, m_MainSlow, Milliseconds(m_MainMax), Milliseconds(m_MainTotal)); }
        }
        internal void RecordMainThread(long ticks)
        {
            bool slow;
            lock (m_Gate)
            {
                m_MainCompleted++;
                m_MainMax = Math.Max(m_MainMax, ticks);
                m_MainTotal += ticks;
                slow = m_SlowCallbackMilliseconds > 0 && Milliseconds(ticks) >= m_SlowCallbackMilliseconds;
                if (slow) m_MainSlow++;
            }
            if (slow)
            {
                try { GameLog.Warn("Main-thread callback took " + Milliseconds(ticks).ToString("F2") + " ms."); }
                catch (Exception error) { UnityEngine.Debug.LogException(error); }
            }
        }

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

        private sealed class Lane
        {
            public readonly LinkedList<SerialWork> Items = new LinkedList<SerialWork>();
            public QueueOptions Options = QueueOptions.Default;
            public bool Configured;
            public int Peak;
            public long Accepted, Finished, Rejected, Dropped;
            public double MaxWait;
            public TaskCompletionSource<bool> Space;
            public void Changed()
            {
                var signal = Space;
                Space = null;
                signal?.TrySetResult(true);
            }
        }

        private static void ValidateQueue(string queue)
        {
            if (string.IsNullOrWhiteSpace(queue)) throw new ArgumentException("A queue name is required.", nameof(queue));
        }

        public void ConfigureQueue(string queue, QueueOptions options)
        {
            ValidateQueue(queue);
            lock (m_Gate)
            {
                if (m_Stopping) throw new ObjectDisposedException(nameof(BackgroundShared));
                if (!m_Lanes.TryGetValue(queue, out var lane)) m_Lanes.Add(queue, lane = new Lane());
                lane.Configured = true;
                lane.Options = options;
                lane.Changed();
            }
        }

        public BackgroundQueueStat[] QueueStats()
        {
            lock (m_Gate)
            {
                var stats = new BackgroundQueueStat[m_Lanes.Count];
                var i = 0;
                var now = Stopwatch.GetTimestamp();
                foreach (var pair in m_Lanes)
                {
                    var lane = pair.Value;
                    var oldest = lane.Items.First?.Next;
                    stats[i++] = new BackgroundQueueStat(pair.Key, lane.Items.Count, lane.Options.Capacity, lane.Peak,
                        lane.Accepted, lane.Finished, lane.Rejected, lane.Dropped,
                        oldest == null ? 0 : Milliseconds(now - oldest.Value.Submitted), lane.MaxWait);
                }
                return stats;
            }
        }
        private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        public void SubmitSerial(string queue, IPoolWork work, Pending pending, BackgroundPriority priority,
            CancellationToken token = default, object latestKey = null, bool barrier = false)
            => TrySubmitSerial(queue, work, pending, priority, token, latestKey, barrier, false, out _);

        // A false return is solely a request to wait and retry admission. No slot or active result is retained.
        public bool TrySubmitSerial(string queue, IPoolWork work, Pending pending, BackgroundPriority priority,
            CancellationToken token, object latestKey, bool barrier, bool wait, out Task<bool> space)
        {
            ValidateQueue(queue);
            space = null;
            SerialWork head = null, removed = null, admitted = null;
            Exception refusal = null;
            lock (m_Gate)
            {
                if (m_Stopping || Pool.IsStopped) refusal = new OperationCanceledException("The background queue stopped.");
                else if (token.IsCancellationRequested) refusal = new OperationCanceledException(token);
                else
                {
                    if (!m_Lanes.TryGetValue(queue, out var lane)) m_Lanes.Add(queue, lane = new Lane());
                    // Only replace within the suffix of explicitly coalescible requests. An ordinary
                    // write or barrier is an ordering boundary, and the admitted head is never removed.
                    LinkedListNode<SerialWork> victim = null;
                    if (latestKey != null)
                    {
                        for (var node = lane.Items.Last; node != null && node != lane.Items.First && node.Value.LatestKey != null; node = node.Previous)
                            if (Equals(node.Value.LatestKey, latestKey)) { victim = node; break; }
                    }
                    var full = lane.Options.Capacity > 0 && lane.Items.Count >= lane.Options.Capacity;
                    if (full && lane.Options.Overflow != QueueOverflow.ReplaceLatest) victim = null;
                    // Never increase a lane already over its new capacity. A barrier is never a drop candidate.
                    if (full && victim == null && !barrier && lane.Options.Overflow == QueueOverflow.DropOldest && lane.Items.Count == lane.Options.Capacity)
                    {
                        for (var node = lane.Items.First?.Next; node != null; node = node.Next)
                            if (!node.Value.Barrier) { victim = node; break; }
                    }
                    if (full && (victim == null || lane.Items.Count > lane.Options.Capacity))
                    {
                        if (wait && lane.Options.Overflow == QueueOverflow.Wait)
                        {
                            if (lane.Space == null) lane.Space = TaskOutcome.Completion<bool>();
                            space = lane.Space.Task;
                            return false;
                        }
                        lane.Rejected++;
                        refusal = new BackgroundQueueFullException(queue);
                    }
                    else
                    {
                        if (victim != null)
                        {
                            removed = victim.Value;
                            lane.Items.Remove(victim);
                            lane.Dropped++;
                        }
                        admitted = new SerialWork(this, queue, work, pending, priority, latestKey, barrier);
                        lane.Items.AddLast(admitted);
                        lane.Accepted++;
                        lane.Peak = Math.Max(lane.Peak, lane.Items.Count);
                        m_Active.Add(pending);
                        if (lane.Items.Count == 1)
                        {
                            if (Inline) head = admitted;
                            else if (!Pool.TryEnqueue(admitted, priority))
                            {
                                lane.Items.Clear();
                                lane.Dropped++;
                                lane.Changed();
                                if (!lane.Configured) m_Lanes.Remove(queue);
                                refusal = new OperationCanceledException("The background pool stopped.");
                            }
                        }
                    }
                }
            }
            removed?.Cancel("superseded or evicted before execution");
            if (refusal != null)
            {
                // Dispose the body's references and publish the specific rejection, not generic shutdown.
                pending.Reject(refusal);
                work.Dropped();
            }
            else
            {
                admitted?.Watch(token);
                head?.Run(0);
            }
            return true;
        }

        // Discard is distinct from cancellation of running work. A waiting serial body can release its references now.
        internal void DiscardSerial(Pending result)
        {
            SerialWork found = null;
            lock (m_Gate)
            {
                foreach (var lane in m_Lanes.Values)
                {
                    foreach (var item in lane.Items)
                        if (ReferenceEquals(item.Result, result)) { found = item; break; }
                    if (found != null) break;
                }
            }
            if (found != null) CancelWaiting(found);
        }

        private void CancelWaiting(SerialWork item)
        {
            var head = false;
            lock (m_Gate)
            {
                if (!m_Lanes.TryGetValue(item.Queue, out var lane)) return;
                var node = lane.Items.Find(item);
                if (node == null) return;
                head = node == lane.Items.First;
                if (head)
                {
                    // The pool may have already granted the head. Never revoke running work.
                    if (Inline || Pool.Withdraw(item) == 0) return;
                }
                else
                {
                    lane.Items.Remove(node);
                    lane.Dropped++;
                    lane.Changed();
                }
            }
            item.Cancel("cancelled before execution");
            if (head) Advance(item, true, true);
        }

        private void Starting(SerialWork item)
        {
            lock (m_Gate)
                if (m_Lanes.TryGetValue(item.Queue, out var lane))
                    lane.MaxWait = Math.Max(lane.MaxWait, Milliseconds(Stopwatch.GetTimestamp() - item.Submitted));
        }

        private SerialWork Advance(SerialWork finished, bool dropped = false, bool forcePool = false)
        {
            LinkedList<SerialWork> refused = null;
            lock (m_Gate)
            {
                if (!m_Lanes.TryGetValue(finished.Queue, out var lane) || lane.Items.First?.Value != finished) return null;
                lane.Items.RemoveFirst();
                if (dropped) lane.Dropped++; else lane.Finished++;
                lane.Changed();
                if (lane.Items.Count == 0)
                {
                    if (!lane.Configured) m_Lanes.Remove(finished.Queue);
                    return null;
                }
                var next = lane.Items.First.Value;
                if (!m_Stopping && Inline && !Pool.IsStopped && !forcePool) return next;
                if (!m_Stopping && Pool.TryEnqueue(next, next.Priority)) return null;
                refused = new LinkedList<SerialWork>(lane.Items);
                lane.Dropped += lane.Items.Count;
                lane.Items.Clear();
                if (!lane.Configured) m_Lanes.Remove(finished.Queue);
            }
            foreach (var item in refused) item.Cancel("the background pool stopped");
            return null;
        }

        private sealed class SerialWork : IPoolWork
        {
            private readonly BackgroundShared m_Owner;
            private readonly object m_WatchGate = new object();
            private CancellationTokenRegistration m_Watch;
            private bool m_Retired;
            public readonly string Queue;
            public readonly IPoolWork Work;
            public readonly Pending Result;
            public readonly BackgroundPriority Priority;
            public readonly object LatestKey;
            public readonly bool Barrier;
            public readonly long Submitted = Stopwatch.GetTimestamp();

            public SerialWork(BackgroundShared owner, string queue, IPoolWork work, Pending result,
                BackgroundPriority priority, object latestKey, bool barrier)
            { m_Owner = owner; Queue = queue; Work = work; Result = result; Priority = priority; LatestKey = latestKey; Barrier = barrier; }

            public void Watch(CancellationToken token)
            {
                if (!token.CanBeCanceled) return;
                CancellationTokenRegistration registration;
                if (ExecutionContext.IsFlowSuppressed()) registration = token.Register(() => m_Owner.CancelWaiting(this));
                else using (ExecutionContext.SuppressFlow()) registration = token.Register(() => m_Owner.CancelWaiting(this));
                lock (m_WatchGate)
                {
                    if (!m_Retired) { m_Watch = registration; return; }
                }
                registration.Dispose();
            }

            private void RetireWatch()
            {
                CancellationTokenRegistration registration;
                lock (m_WatchGate)
                {
                    m_Retired = true;
                    registration = m_Watch;
                    m_Watch = default;
                }
                registration.Dispose();
            }

            public void Run(int worker)
            {
                for (var item = this; item != null; item = m_Owner.Advance(item))
                {
                    item.RetireWatch();
                    m_Owner.Starting(item);
                    try { item.Work.Run(worker); }
                    catch (Exception error)
                    {
                        item.Result.Reject(error);
                        GameLog.Error("Background: sequential work failed.", error);
                    }
                }
            }

            public void Cancel(string why)
            {
                RetireWatch();
                Result.Reject(new OperationCanceledException(why));
                Work.Dropped();
            }

            public void Dropped()
            {
                Cancel("the background pool stopped");
                m_Owner.Advance(this, true)?.Run(0);
            }
        }

        /// <summary>Closes both admission and delivery before any shutdown wait or user release hook.</summary>
        public void Stop()
        {
            Pending[] active;
            var waiting = new List<SerialWork>();
            lock (m_Gate)
            {
                if (m_Stopping)
                    return;
                m_Stopping = true;
                foreach (var lane in m_Lanes.Values)
                {
                    // The head is owned by the pool or the inline caller; never race its Run/Dropped.
                    for (var node = lane.Items.First?.Next; node != null; node = node.Next)
                        waiting.Add(node.Value);
                    lane.Changed();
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
                work.Cancel("the background queue stopped");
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
