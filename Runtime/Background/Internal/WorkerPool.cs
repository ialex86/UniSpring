using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace UniSpring.Background.Internal
{
    /// <summary>A piece of work for the pool; <c>worker</c> is the slot of the thread that runs it.</summary>
    internal interface IPoolWork
    {
        void Run(int worker);

        /// <summary>
        /// The pool stopped before any thread took this copy: it never runs. Called once per dropped copy, on the
        /// thread that stopped the pool, outside the pool's lock.
        /// </summary>
        void Dropped();
    }

    /// <summary>A ring of waiting work; used under the pool's gate only.</summary>
    internal sealed class WorkQueue
    {
        private IPoolWork[] m_Items = new IPoolWork[32];
        private int m_Head;

        public int Count { get; private set; }

        public void Enqueue(IPoolWork work)
        {
            if (Count == m_Items.Length)
                Grow();
            m_Items[(m_Head + Count) % m_Items.Length] = work;
            Count++;
        }

        public IPoolWork Dequeue()
        {
            if (Count == 0)
                return null;
            var work = m_Items[m_Head];
            m_Items[m_Head] = null;
            m_Head = (m_Head + 1) % m_Items.Length;
            Count--;
            return work;
        }

        /// <summary>Takes every waiting copy of <paramref name="work"/> out; how many there were.</summary>
        public int Remove(IPoolWork work)
        {
            var kept = 0;
            var removed = 0;
            var count = Count;
            for (var index = 0; index < count; index++)
            {
                var slot = (m_Head + index) % m_Items.Length;
                var item = m_Items[slot];
                m_Items[slot] = null;
                if (ReferenceEquals(item, work))
                {
                    removed++;
                    continue;
                }

                m_Items[(m_Head + kept) % m_Items.Length] = item;
                kept++;
            }

            Count = kept;
            return removed;
        }

        /// <summary>Takes every waiting item out, into <paramref name="into"/>.</summary>
        public void Drain(List<IPoolWork> into)
        {
            for (var index = 0; index < Count; index++)
                into.Add(m_Items[(m_Head + index) % m_Items.Length]);
            Array.Clear(m_Items, 0, m_Items.Length);
            m_Head = 0;
            Count = 0;
        }

        private void Grow()
        {
            var grown = new IPoolWork[m_Items.Length * 2];
            for (var index = 0; index < Count; index++)
                grown[index] = m_Items[(m_Head + index) % m_Items.Length];
            m_Items = grown;
            m_Head = 0;
        }
    }

    /// <summary>
    /// The one pool of threads every background computation works on. Its threads are its own (never the .NET
    /// thread pool, never Unity's job workers), started when the first work arrives; how many there are, their
    /// priority and how often the normal and the low queue are served first come from the settings and may change
    /// while it runs: high work goes first, but neither of the others waits more than its turn. A
    /// thread has a slot (0 .. <see cref="Capacity"/> - 1) for the whole of its life: per-thread contexts are
    /// indexed by it. Handing work over allocates nothing.
    /// </summary>
    internal sealed class WorkerPool
    {
        private readonly object m_Gate = new object();
        private readonly WorkQueue[] m_Queues = { new WorkQueue(), new WorkQueue(), new WorkQueue() };
        private readonly bool[] m_Alive;
        private readonly ParameterizedThreadStart m_Work;
        private int m_Target;
        private int m_Threads;
        private int m_Busy;
        private int m_LowEvery = 8;
        private int m_NormalEvery = 4;
        private int m_SinceLow;
        private int m_SinceNormal;
        private int m_SinceHigh;
        private bool m_LastLow;
        private ThreadPriority m_Priority = ThreadPriority.BelowNormal;
        private bool m_Stopped;
        private long m_BusyTicks;
        private Exception m_Fault;

        [ThreadStatic] private static WorkerPool t_Pool;
        [ThreadStatic] private static int t_Slot;

        /// <param name="capacity">The most threads the pool ever has (the slots).</param>
        public WorkerPool(int capacity)
        {
            Capacity = Math.Max(1, capacity);
            m_Alive = new bool[Capacity];
            m_Target = Auto(Capacity);
            m_Work = Work;
        }

        public int Capacity { get; }

        /// <summary>The cores minus two (the main thread and the render thread), one at least.</summary>
        public static int Auto(int cores) => Math.Max(1, cores - 2);

        public int Workers
        {
            get
            {
                lock (m_Gate)
                    return m_Target;
            }
        }

        public int Threads
        {
            get
            {
                lock (m_Gate)
                    return m_Threads;
            }
        }

        public int Busy
        {
            get
            {
                lock (m_Gate)
                    return m_Busy;
            }
        }

        public long BusyTicks => Interlocked.Read(ref m_BusyTicks);

        /// <summary>Stopped for good: work that still waited was dropped and never runs.</summary>
        public bool IsStopped
        {
            get
            {
                lock (m_Gate)
                    return m_Stopped;
            }
        }

        public int Queued(BackgroundPriority priority)
        {
            lock (m_Gate)
                return m_Queues[(int)priority].Count;
        }

        /// <summary>The slot of the calling thread; -1 when it is not one of this pool's.</summary>
        public int CurrentSlot => ReferenceEquals(t_Pool, this) ? t_Slot : -1;

        /// <summary>
        /// The number of threads (0: automatic), their priority and the low queue's turn. Fewer threads: the
        /// surplus ones end after the work they are on; more: started when work next arrives.
        /// </summary>
        public void Configure(int workers, ThreadPriority priority, int lowEvery, int normalEvery = 4)
        {
            lock (m_Gate)
            {
                m_Target = Math.Min(Capacity, workers <= 0 ? Auto(Capacity) : workers);
                m_Priority = priority;
                m_LowEvery = Math.Max(2, lowEvery);
                m_NormalEvery = Math.Max(2, normalEvery);
                if (HasWork())
                    EnsureThreads();
                Monitor.PulseAll(m_Gate);
            }
        }

        /// <summary><paramref name="copies"/> of <paramref name="work"/> wait for a thread each.</summary>
        public void Enqueue(IPoolWork work, BackgroundPriority priority, int copies = 1)
        {
            if (!TryEnqueue(work, priority, copies))
                throw new InvalidOperationException("UniSpring Background: the pool is stopped.");
        }

        /// <summary>As <see cref="Enqueue"/>; false (and nothing queued) when the pool is stopped.</summary>
        public bool TryEnqueue(IPoolWork work, BackgroundPriority priority, int copies = 1)
        {
            if (work == null)
                throw new ArgumentNullException(nameof(work));
            lock (m_Gate)
            {
                if (m_Stopped)
                    return false;
                var queue = m_Queues[(int)priority];
                for (var copy = 0; copy < copies; copy++)
                    queue.Enqueue(work);
                EnsureThreads();
                if (copies == 1)
                    Monitor.Pulse(m_Gate);
                else
                    Monitor.PulseAll(m_Gate);
            }

            return true;
        }

        /// <summary>Takes the copies of <paramref name="work"/> that no thread has picked up yet out of the queues.</summary>
        public int Withdraw(IPoolWork work)
        {
            lock (m_Gate)
            {
                var removed = 0;
                for (var index = 0; index < m_Queues.Length; index++)
                    removed += m_Queues[index].Remove(work);
                return removed;
            }
        }

        /// <summary>An exception a piece of work let through (it should not), for the main thread to report.</summary>
        public Exception TakeFault() => Interlocked.Exchange(ref m_Fault, null);

        /// <summary>
        /// For good: waiting work is dropped, the threads end after the work they are on. False when some thread
        /// was still working after <paramref name="timeoutMs"/>.
        /// </summary>
        public bool Stop(int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            Close();
            lock (m_Gate)
            {
                while (m_Threads > 0)
                {
                    var left = timeoutMs - (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
                    if (left <= 0)
                        return false;
                    Monitor.Wait(m_Gate, left);
                }
            }

            return true;
        }

        /// <summary>Closes admission and drops queued copies before waiting for running work.</summary>
        public void Close()
        {
            var dropped = new List<IPoolWork>();
            lock (m_Gate)
            {
                if (m_Stopped)
                    return;
                m_Stopped = true;
                for (var index = 0; index < m_Queues.Length; index++)
                    m_Queues[index].Drain(dropped);
                Monitor.PulseAll(m_Gate);
            }

            // Outside the lock: what waits for this work (an [Async] caller, a waiter on a chunk job) is told.
            for (var index = 0; index < dropped.Count; index++)
            {
                try
                {
                    dropped[index].Dropped();
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref m_Fault, exception, null);
                }
            }

        }

        private bool HasWork() => m_Queues[0].Count + m_Queues[1].Count + m_Queues[2].Count > 0;

        /// <summary>Under the gate: a thread for every slot below the target that has none.</summary>
        private void EnsureThreads()
        {
            for (var slot = 0; slot < m_Target; slot++)
            {
                if (m_Alive[slot])
                    continue;
                m_Alive[slot] = true;
                m_Threads++;
                var thread = new Thread(m_Work)
                {
                    IsBackground = true,
                    Name = "UniSpring background " + slot,
                    Priority = m_Priority
                };
                // A worker must not inherit a submitter's ambient transaction or other AsyncLocal state.
                if (ExecutionContext.IsFlowSuppressed())
                    thread.Start(slot);
                else
                    using (ExecutionContext.SuppressFlow())
                        thread.Start(slot);
            }
        }

        /// <summary>
        /// Under the gate: the next work. High first; but a queue that has not been served for its number of
        /// hand-outs (normal: <c>normalEvery</c>, low: <c>lowEvery</c>) goes first, so a steady stream of more
        /// urgent work never starves it.
        /// </summary>
        private IPoolWork Take()
        {
            var highWaiting = m_Queues[(int)BackgroundPriority.High].Count > 0;
            var normalWaiting = m_Queues[(int)BackgroundPriority.Normal].Count > 0;
            var lowWaiting = m_Queues[(int)BackgroundPriority.Low].Count > 0;
            // The common case has one active priority. No other queue accrues waiting turns, so avoid
            // fairness bookkeeping under the contended gate for every short managed round.
            if (normalWaiting && !highWaiting && !lowWaiting)
            {
                m_SinceHigh = m_SinceLow = m_SinceNormal = 0;
                m_LastLow = false;
                return m_Queues[(int)BackgroundPriority.Normal].Dequeue();
            }
            if (highWaiting && !normalWaiting && !lowWaiting)
            {
                m_SinceHigh = m_SinceLow = m_SinceNormal = 0;
                return m_Queues[(int)BackgroundPriority.High].Dequeue();
            }
            if (lowWaiting && !highWaiting && !normalWaiting)
            {
                m_SinceHigh = m_SinceLow = m_SinceNormal = 0;
                m_LastLow = true;
                return m_Queues[(int)BackgroundPriority.Low].Dequeue();
            }
            m_SinceHigh = Age(m_SinceHigh, highWaiting);
            m_SinceNormal = Age(m_SinceNormal, normalWaiting);
            m_SinceLow = Age(m_SinceLow, lowWaiting);

            // Even with lowEvery == normalEvery == 2, reserve a turn for High.
            if (highWaiting && m_SinceHigh >= 3)
                return From(BackgroundPriority.High);

            var lowDue = lowWaiting && m_SinceLow >= m_LowEvery;
            var normalDue = normalWaiting && m_SinceNormal >= m_NormalEvery;
            // If both are due, prefer the one that has actually waited longer.
            if (lowDue && (!normalDue || m_SinceLow > m_SinceNormal ||
                           m_SinceLow == m_SinceNormal && !m_LastLow))
                return From(BackgroundPriority.Low);
            if (normalDue)
                return From(BackgroundPriority.Normal);
            for (var index = 0; index < m_Queues.Length; index++)
            {
                if (m_Queues[index].Count > 0)
                    return From((BackgroundPriority)index);
            }

            return null;
        }

        // Empty queues do not accumulate debt; saturated counters cannot wrap on a long-running server.
        private static int Age(int age, bool waiting)
            => !waiting ? 0 : age == int.MaxValue ? age : age + 1;

        /// <summary>Under the gate: the next work of that queue; a queue that is served starts counting again.</summary>
        private IPoolWork From(BackgroundPriority priority)
        {
            if (priority == BackgroundPriority.High)
                m_SinceHigh = 0;
            if (priority == BackgroundPriority.Low)
            {
                m_SinceLow = 0;
                m_LastLow = true;
            }
            if (priority == BackgroundPriority.Normal)
            {
                m_SinceNormal = 0;
                m_LastLow = false;
            }
            return m_Queues[(int)priority].Dequeue();
        }

        private void Work(object state)
        {
            var slot = (int)state;
            t_Pool = this;
            t_Slot = slot;
            var thread = Thread.CurrentThread;
            while (true)
            {
                IPoolWork work;
                lock (m_Gate)
                {
                    while (true)
                    {
                        if (m_Stopped || slot >= m_Target)
                        {
                            m_Alive[slot] = false;
                            m_Threads--;
                            if (!m_Stopped && HasWork())
                                EnsureThreads();
                            Monitor.PulseAll(m_Gate);
                            return;
                        }

                        if (HasWork())
                        {
                            work = Take();
                            break;
                        }

                        Monitor.Wait(m_Gate);
                    }

                    m_Busy++;
                    if (thread.Priority != m_Priority)
                        thread.Priority = m_Priority;
                }

                var started = Stopwatch.GetTimestamp();
                try
                {
                    work.Run(slot);
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref m_Fault, exception, null);
                }

                Interlocked.Add(ref m_BusyTicks, Stopwatch.GetTimestamp() - started);
                lock (m_Gate)
                    m_Busy--;
            }
        }
    }

    /// <summary>
    /// Elements worked off in chunks by several threads at once: armed on one thread, its copies queued, each copy
    /// takes chunks until none is left. It is done when every chunk is worked off and no copy is still running or
    /// waiting (waiting copies are withdrawn), so it can be armed again without a late copy seeing the new round.
    /// </summary>
    internal abstract class ChunkJob : IPoolWork
    {
        private readonly object m_Lock = new object();
        private int m_Count;
        private int m_Chunk = 1;
        private int m_Chunks;
        private int m_Next;
        private int m_Left;
        private int m_Outstanding;
        private WorkerPool m_Pool;
        private volatile bool m_Cancelled;

        public int Chunks => m_Chunks;

        /// <summary>One element; must not throw (a failure is the subclass's to keep).</summary>
        protected abstract void Execute(int index, int worker);

        public void Arm(int count, int chunk)
        {
            m_Cancelled = false;
            m_Count = Math.Max(0, count);
            m_Chunk = Math.Max(1, chunk);
            m_Chunks = (m_Count + m_Chunk - 1) / m_Chunk;
            m_Next = 0;
            Volatile.Write(ref m_Left, m_Chunks);
        }

        /// <summary>Queues <paramref name="copies"/> of the job.</summary>
        public void Launch(WorkerPool pool, BackgroundPriority priority, int copies)
        {
            if (copies <= 0)
                return;
            lock (m_Lock)
                m_Outstanding += copies;
            pool.Enqueue(this, priority, copies);
        }

        /// <summary>Drop queued copies; running copies still own their worker contexts until they exit.</summary>
        public void Cancel(WorkerPool pool)
        {
            m_Cancelled = true;
            var removed = pool.Withdraw(this);
            lock (m_Lock)
            {
                m_Outstanding -= removed;
                Monitor.PulseAll(m_Lock);
            }
        }

        public void Run(int worker)
        {
            try
            {
                Drain(worker);
            }
            finally
            {
                lock (m_Lock)
                {
                    m_Outstanding--;
                    Monitor.PulseAll(m_Lock);
                }
            }
        }

        /// <summary>A copy the stopped pool dropped: it will not come.</summary>
        public void Dropped()
        {
            lock (m_Lock)
            {
                m_Outstanding--;
                Monitor.PulseAll(m_Lock);
            }
        }

        /// <summary>Works chunks off on the calling thread until none is left.</summary>
        public void Drain(int worker)
        {
            while (true)
            {
                if (m_Cancelled)
                    return;
                var chunk = Interlocked.Increment(ref m_Next) - 1;
                if (chunk >= m_Chunks)
                    return;
                var from = chunk * m_Chunk;
                var to = Math.Min(m_Count, from + m_Chunk);
                try
                {
                    for (var index = from; index < to; index++)
                        Execute(index, worker);
                }
                finally
                {
                    if (Interlocked.Decrement(ref m_Left) == 0)
                    {
                        lock (m_Lock)
                            Monitor.PulseAll(m_Lock);
                    }
                }
            }
        }

        /// <summary>Done, without waiting: every chunk worked off and no copy left running.</summary>
        public bool Poll(WorkerPool pool)
        {
            if (!m_Cancelled && Volatile.Read(ref m_Left) > 0)
                return false;
            var removed = pool.Withdraw(this);
            lock (m_Lock)
            {
                m_Outstanding -= removed;
                return m_Outstanding <= 0;
            }
        }

        /// <summary>Waits until it is done; false when <paramref name="timeoutMs"/> (below zero: no limit) ran out.</summary>
        public bool Wait(WorkerPool pool, int timeoutMs)
        {
            m_Pool = pool;
            var watch = Stopwatch.StartNew();
            lock (m_Lock)
            {
                while (!m_Cancelled && Volatile.Read(ref m_Left) > 0)
                {
                    if (!WaitOn(watch, timeoutMs))
                        return false;
                }
            }

            var removed = pool.Withdraw(this);
            lock (m_Lock)
            {
                m_Outstanding -= removed;
                while (m_Outstanding > 0)
                {
                    if (!WaitOn(watch, timeoutMs))
                        return false;
                }
            }

            return true;
        }

        private bool WaitOn(Stopwatch watch, int timeoutMs)
        {
            if (timeoutMs < 0)
            {
                // In slices: a pool that stops meanwhile drops the copies still waiting, and nobody would wake us.
                Monitor.Wait(m_Lock, 50);
                return !m_Pool.IsStopped;
            }

            var left = timeoutMs - (int)watch.ElapsedMilliseconds;
            if (left <= 0)
                return false;
            Monitor.Wait(m_Lock, left);
            return true;
        }
    }

    /// <summary>The job behind <see cref="IBackgroundParallel.For"/>: one per thread slot, reused.</summary>
    internal sealed class ForJob : ChunkJob
    {
        private Action<int, int> m_Body;
        private Exception m_Failure;

        public bool InUse;

        public void Set(Action<int, int> body)
        {
            m_Body = body;
            m_Failure = null;
        }

        public Exception TakeFailure()
        {
            var failure = m_Failure;
            m_Failure = null;
            m_Body = null;
            return failure;
        }

        protected override void Execute(int index, int worker)
        {
            if (Volatile.Read(ref m_Failure) != null)
                return;
            try
            {
                m_Body(index, worker);
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref m_Failure, exception, null);
            }
        }
    }
}
