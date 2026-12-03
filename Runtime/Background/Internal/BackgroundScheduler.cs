using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using UniSpring.Logging;
using Unity.Jobs;

namespace UniSpring.Background.Internal
{
    /// <summary>What the scheduler needs from the engine; a test gives its own.</summary>
    internal interface IBackgroundHost
    {
        /// <summary>Real seconds.</summary>
        double Now { get; }

        /// <summary>False for a destroyed Unity object.</summary>
        bool IsAlive(object target);

        /// <summary>False for a disabled or inactive component.</summary>
        bool IsActive(object target);

        /// <summary>The platform has threads (WebGL has none).</summary>
        bool Threads { get; }

        void FlushJobs();

        void SetJobWorkers(int count);
    }

    /// <summary>
    /// The scheduler of the background computations: one step a frame on the main thread. For every computation it
    /// decides what the business code never sees — wait for the round in flight, apply the one that is done, or
    /// gather and send the next. The main thread never waits for work, except when the container stops (within the
    /// shutdown timeout) and in inline mode: a computation removed while its round runs is released at a later
    /// step, once that work has ended.
    /// </summary>
    internal sealed class BackgroundScheduler :
        IBackgroundRegistry, IBackgroundRounds, IBackgroundParallel, IBackgroundSettings, IBackgroundStats
    {
        private readonly IBackgroundHost m_Host;
        private readonly BackgroundShared m_Shared;
        private readonly WorkerPool m_Pool;
        private readonly List<Entry> m_Entries = new List<Entry>();
        private readonly List<Entry> m_Stepping = new List<Entry>();

        /// <summary>Removed while their round ran: released once that work has ended.</summary>
        private readonly Queue<Entry> m_Retiring = new Queue<Entry>();
        private readonly ConditionalWeakTable<object, Entry> m_ByTarget = new ConditionalWeakTable<object, Entry>();
        private readonly Queue<OnceJob> m_Once = new Queue<OnceJob>();
        private readonly ForJob[] m_ForJobs;
        private readonly int m_MainThread;
        private BackgroundSettings m_Settings;
        private long m_BudgetTicks;
        private bool m_Inline;
        private bool m_Stopped;
        private bool m_InStep;
        private long m_Frame;
        private long m_StatBusyTicks;
        private long m_StatAt;

        /// <summary>With a frame budget: the computation the next step starts at (the first one put off last time).</summary>
        private int m_Cursor;
        private Entry m_Next;

        /// <summary>Tests: a round is applied this many steps after its start at the earliest.</summary>
        internal int Delay;

        /// <summary>Tests: no round in flight is ever done.</summary>
        internal bool Hold;

        private struct OnceJob
        {
            public JobHandle Jobs;
            public Action Done;
            public Action Cleanup;
        }

        public BackgroundScheduler(BackgroundShared shared, BackgroundSettings settings, IBackgroundHost host)
        {
            m_Shared = shared ?? throw new ArgumentNullException(nameof(shared));
            m_Host = host ?? throw new ArgumentNullException(nameof(host));
            m_Pool = shared.Pool;
            m_MainThread = Thread.CurrentThread.ManagedThreadId;
            m_ForJobs = new ForJob[m_Pool.Capacity];
            for (var slot = 0; slot < m_ForJobs.Length; slot++)
                m_ForJobs[slot] = new ForJob();
            m_StatAt = Stopwatch.GetTimestamp();
            Use(settings ?? new BackgroundSettings());
        }

        internal WorkerPool Pool => m_Pool;

        internal bool IsInline => m_Inline;
        internal bool IsStopped => m_Stopped;

        // ------------------------------------------------------------------ registry

        public IDisposable Add(object computation) => new Registration(this, AddEntry(computation, false));

        /// <summary>A bean: it stays until the container stops.</summary>
        internal void AddBean(object computation) => AddEntry(computation, true);

        /// <summary>Whether the object is a computation to add (it carries the attribute).</summary>
        internal static bool IsComputation(object target)
            => target != null && target.GetType().IsDefined(typeof(BackgroundAttribute), true);

        internal bool Has(object computation)
        {
            Entry entry;
            return computation != null && m_ByTarget.TryGetValue(computation, out entry) && !entry.Gone;
        }

        private Entry AddEntry(object computation, bool bean)
        {
            AssertMainThread();
            if (computation == null)
                throw new ArgumentNullException(nameof(computation));
            if (m_Stopped)
                throw new InvalidOperationException("UniSpring Background: the scheduler is stopped.");
            if (m_Shared.IsStopping)
                throw new InvalidOperationException("UniSpring Background: the container is stopping.");
            Entry known;
            if (m_ByTarget.TryGetValue(computation, out known))
            {
                if (!known.Gone)
                    throw new InvalidOperationException("UniSpring Background: " + known.Name + " is added already.");
                throw new InvalidOperationException("UniSpring Background: " + known.Name +
                    " is still retiring; wait for OnReleased before adding the same object again.");
            }

            var entry = EntryFactory.Create(computation, m_Pool.Capacity);
            entry.Bean = bean;
            entry.AppliedAt = m_Host.Now;
            Override(entry);
            m_Entries.Add(entry);
            m_ByTarget.Add(computation, entry);
            return entry;
        }

        public void Once(JobHandle jobs, Action done, Action cleanup)
        {
            AssertMainThread();
            if (done == null)
                throw new ArgumentNullException(nameof(done));
            if (m_Stopped || m_Shared.IsStopping)
                throw new InvalidOperationException("UniSpring Background: the scheduler is stopping.");
            m_Once.Enqueue(new OnceJob { Jobs = jobs, Done = done, Cleanup = cleanup });
            m_Host.FlushJobs();
        }

        // ------------------------------------------------------------------ rounds

        public void Discard(object computation)
        {
            AssertMainThread();
            var entry = Find(computation);
            if (!entry.InFlight)
                return;
            entry.DiscardRound = true;
            entry.Cancelled = true;
        }

        public void Request(object computation)
        {
            AssertMainThread();
            Find(computation).Requested = true;
        }

        public double SinceApplied(object computation)
        {
            AssertMainThread();
            return Math.Max(0.0, m_Host.Now - Find(computation).AppliedAt);
        }

        public bool IsCancelled(object computation)
        {
            Entry entry;
            return computation == null || !m_ByTarget.TryGetValue(computation, out entry) || entry.Cancelled;
        }

        private Entry Find(object computation)
        {
            Entry entry;
            if (computation == null || !m_ByTarget.TryGetValue(computation, out entry))
                throw new InvalidOperationException(
                    "UniSpring Background: " + (computation != null ? computation.GetType().FullName : "null") +
                    " is not a background computation of this scheduler.");
            return entry;
        }

        // ------------------------------------------------------------------ the step

        /// <summary>One frame, on the main thread.</summary>
        public void Step()
        {
            AssertMainThread();
            if (m_Stopped || m_InStep)
                return;
            m_InStep = true;
            try { StepCore(); }
            finally
            {
                m_Stepping.Clear();
                if (m_Stopped)
                    m_Next = null;
                m_InStep = false;
            }
        }

        private void StepCore()
        {
            // An idle scheduler must not read the clock, build a stepping list or touch the delivery queue.
            if (m_Entries.Count == 0 && m_Once.Count == 0 && m_Retiring.Count == 0 &&
                !m_Shared.HasDelivery && !BackgroundLoop.HasRetired)
            {
                m_Frame++;
                ReportPoolFault();
                return;
            }
            var budget = m_BudgetTicks;
            var frameStarted = budget > 0 ? Stopwatch.GetTimestamp() : 0L;
            m_Frame++;
            var now = m_Host.Now;
            if (BackgroundLoop.HasRetired)
                BackgroundLoop.PumpRetired();
            ReportPoolFault();
            StepRetiring(now);
            if (m_Stopped)
                return;

            var spent = budget > 0 ? Stopwatch.GetTimestamp() - frameStarted : 0L;
            var regularRan = false;
            var jobs = false;
            m_Stepping.Clear();
            m_Stepping.AddRange(m_Entries);
            var count = m_Stepping.Count;
            // With a budget the step starts where the last one had to stop, so no computation is always last.
            var remembered = budget > 0 && m_Next != null ? m_Stepping.IndexOf(m_Next) : -1;
            var start = budget > 0 && count > 0 ? remembered >= 0 ? remembered : m_Cursor % count : 0;
            var putOff = -1;
            for (var offset = 0; offset < count && !m_Stopped; offset++)
            {
                var index = (start + offset) % count;
                if (budget > 0)
                    spent = Stopwatch.GetTimestamp() - frameStarted;
                bool progressed;
                if (!Step(m_Stepping[index], now, budget, ref spent, ref jobs, ref regularRan, out progressed) && putOff < 0)
                    putOff = progressed ? (index + 1) % count : index;
            }

            m_Cursor = putOff >= 0 ? putOff : 0;
            m_Next = !m_Stopped && putOff >= 0 ? m_Stepping[putOff] : null;
            m_Stepping.Clear();

            if (jobs)
                m_Host.FlushJobs();
            if (m_Stopped)
                return;
            StepOnce();
            if (budget > 0)
                spent = Stopwatch.GetTimestamp() - frameStarted;
            m_Shared.Deliver(budget > 0 ? Math.Max(0L, budget - spent) : -1L);
        }

        /// <summary>The frame budget in stopwatch ticks; 0: none.</summary>
        private long BudgetTicks()
        {
            var ms = m_Settings.frameBudgetMs;
            // NaN and every non-positive value mean no budget; test that first, the common case.
            if (!(ms > 0f))
                return 0L;
            if (float.IsInfinity(ms))
                return long.MaxValue;
            var ticks = ms * (double)Stopwatch.Frequency / 1000.0;
            return ticks >= long.MaxValue ? long.MaxValue : (long)Math.Max(1.0, ticks);
        }
        /// <summary>One computation's part of the frame; false when the frame budget put something of it off.</summary>
        private bool Step(Entry entry, double now, long budget, ref long spent, ref bool jobs,
            ref bool regularRan, out bool progressed)
        {
            progressed = false;
            if (entry.Gone)
                return true;
            if (!m_Host.IsAlive(entry.Target))
            {
                Drop(entry);
                return true;
            }

            try
            {
                if (entry.InFlight)
                {
                    entry.FramesInFlight++;
                    if (!Ready(entry))
                    {
                        Stall(entry, now);
                        return true;
                    }

                    if (OverBudget(entry, budget, spent, regularRan))
                    {
                        entry.Stat.Deferred++;
                        return false;
                    }

                    MarkProgress(entry, ref regularRan, ref progressed);
                    Finish(entry, now, ref spent);
                    // Apply may have stopped the container reentrantly: do not gather the next round then.
                    if (entry.Gone || m_Stopped)
                        return true;
                }

                if (!MayStart(entry, now))
                    return true;
                if (OverBudget(entry, budget, spent, regularRan))
                {
                    entry.Stat.Deferred++;
                    return false;
                }

                MarkProgress(entry, ref regularRan, ref progressed);
                var started = budget > 0 ? Stopwatch.GetTimestamp() : 0L;
                var sent = Start(entry, now, ref jobs);
                if (budget > 0)
                    spent += Stopwatch.GetTimestamp() - started;
                if (!sent || entry.Gone || m_Stopped || !m_Inline || !Ready(entry))
                    return true;
                if (OverBudget(entry, budget, spent, regularRan))
                {
                    entry.Stat.Deferred++;
                    return false;
                }

                MarkProgress(entry, ref regularRan, ref progressed);
                Finish(entry, now, ref spent);
            }
            catch (Exception exception)
            {
                Fail(entry, exception, now);
            }

            return true;
        }

        private bool Ready(Entry entry)
            => !Hold && entry.FramesInFlight >= Delay && entry.Poll(m_Pool);

        /// <summary>Soft budget: High and at least one regular work unit always make progress.</summary>
        private static bool OverBudget(Entry entry, long budget, long spent, bool regularRan)
            => budget > 0 && entry.Priority != BackgroundPriority.High && regularRan && spent >= budget;

        private static void MarkProgress(Entry entry, ref bool regularRan, ref bool progressed)
        {
            progressed = true;
            if (entry.Priority != BackgroundPriority.High)
                regularRan = true;
        }

        /// <summary>
        /// A round may start: the pace is counted from the start of the last round and read now, so a setting
        /// that changes it takes effect at once.
        /// </summary>
        private bool MayStart(Entry entry, double now)
            => entry.Enabled && m_Host.IsActive(entry.Target) &&
               (entry.Requested || !entry.Started || now >= entry.StartedAt + entry.Every);

        /// <summary>Gathers and sends a round; false when there was nothing to work out.</summary>
        private bool Start(Entry entry, double now, ref bool jobs)
        {
            entry.Cancelled = false;
            entry.DiscardRound = false;
            var started = Stopwatch.GetTimestamp();
            bool gathered;
            entry.GatherMarker.Begin();
            // A reentrant stop must not release buffers still used by this callback.
            entry.InCallback = true;
            try
            {
                gathered = entry.Gather();
            }
            finally
            {
                entry.InCallback = false;
                entry.GatherMarker.End();
            }

            Smooth(ref entry.Stat.LastGatherMs, ref entry.Stat.GatherMs, Ms(Stopwatch.GetTimestamp() - started));
            if (!gathered || entry.Gone || m_Stopped)
                return false;

            // Inline compute and a Unity job's Schedule run user code on the main thread too.
            entry.InCallback = true;
            try
            {
                if (m_Inline)
                    entry.RunInline();
                else
                    entry.Launch(m_Pool);
            }
            finally
            {
                entry.InCallback = false;
            }
            jobs |= entry.UsesJobs;
            entry.InFlight = true;
            entry.Requested = false;
            entry.StallReported = false;
            entry.FramesInFlight = 0;
            entry.StartedAt = now;
            entry.StartedFrame = m_Frame;
            entry.Started = true;
            entry.Stat.Rounds++;
            return true;
        }

        /// <summary>The round in flight is done: applied, unless it was discarded or its work failed.</summary>
        private void Finish(Entry entry, double now, ref long spentTicks)
        {
            // Poll only observes completion. Jobs must Complete on the main thread before Apply/reuse.
            if (!entry.CompleteReady(m_Pool))
                return;
            entry.InFlight = false;
            Smooth(ref entry.Stat.LastComputeMs, ref entry.Stat.ComputeMs, Ms(entry.ComputeTicks));
            var failure = entry.TakeFailure();
            if (entry.DiscardRound || entry.Cancelled)
            {
                entry.DiscardRound = false;
                entry.Cancelled = false;
                return;
            }

            if (failure != null)
            {
                Fail(entry, failure, now);
                return;
            }

            ReportElements(entry, now);
            var started = Stopwatch.GetTimestamp();
            entry.ApplyMarker.Begin();
            entry.InCallback = true;
            try
            {
                entry.Apply();
            }
            finally
            {
                entry.InCallback = false;
                entry.ApplyMarker.End();
                var spent = Stopwatch.GetTimestamp() - started;
                spentTicks += spent;
                Smooth(ref entry.Stat.LastApplyMs, ref entry.Stat.ApplyMs, Ms(spent));
            }

            entry.AppliedAt = now;
            entry.Stat.LatencyFrames = (int)(m_Frame - entry.StartedFrame);
        }

        /// <summary>Elements that failed are counted and reported; the round is applied all the same.</summary>
        private void ReportElements(Entry entry, double now)
        {
            var elements = entry as IElementFailures;
            if (elements == null || elements.FailedCount == 0)
                return;
            entry.Stat.Failures += elements.FailedCount;
            Report(entry, elements.TakeElementFailure(), now, elements.FailedCount + " of its elements failed");
        }

        private void Stall(Entry entry, double now)
        {
            var limit = m_Settings.stallWarnSeconds;
            if (entry.StallReported || limit <= 0f || Hold || now - entry.StartedAt < limit)
                return;
            entry.StallReported = true;
            GameLog.Warn("Background: a round of " + entry.Name + " has been in flight for more than " + limit +
                         " s; the game goes on with its last result.");
        }

        /// <summary>A step of the computation threw: reported (not too often), then kept or stopped by its policy.</summary>
        private void Fail(Entry entry, Exception exception, double now)
        {
            entry.Stat.Failures++;
            Report(entry, exception, now, "failed");
            if (entry.Options.OnFailure != BackgroundFailure.Stop || entry.Gone)
                return;
            Drop(entry);
            if (entry.Stopped == null)
                return;
            try
            {
                entry.Stopped.OnStopped(exception);
            }
            catch (Exception stopping)
            {
                GameLog.Error("Background: " + entry.Name + ".OnStopped failed.", stopping);
            }
        }

        private void Report(Entry entry, Exception exception, double now, string what)
        {
            if (now < entry.NextReport)
            {
                entry.Suppressed++;
                return;
            }

            var skipped = entry.Suppressed > 0 ? " (" + entry.Suppressed + " more failures since the last report)" : "";
            var stops = entry.Options.OnFailure == BackgroundFailure.Stop ? "; it stops" : "; it goes on with its next round";
            entry.Suppressed = 0;
            entry.NextReport = now + Math.Max(0f, m_Settings.failureReportSeconds);
            GameLog.Error("Background: " + entry.Name + " " + what + stops + skipped + ".", exception);
        }

        private void ReportPoolFault()
        {
            var fault = m_Pool.TakeFault();
            if (fault == null)
                return;
            GameLog.Error("Background: work on the pool let an exception through.", fault);
        }

        /// <summary>
        /// Removes the computation without waiting: its round in flight is cancelled and never applied, and it is
        /// released (buffers, <see cref="IBackgroundReleased"/>) as soon as no work of it runs — now, or at a later
        /// step.
        /// </summary>
        private void Drop(Entry entry)
        {
            if (entry.Gone)
                return;
            entry.Gone = true;
            m_Entries.Remove(entry);
            if (!entry.InFlight && !entry.InCallback && TryFinishRetiringSafe(entry))
            {
                Release(entry);
                return;
            }

            entry.Cancelled = true;
            if (entry.InFlight && !entry.InCallback)
                entry.CancelWork(m_Pool);
            if (!entry.InCallback && TryFinishRetiringSafe(entry))
            {
                Retire(entry);
                return;
            }

            entry.RetiredAt = m_Host.Now;
            m_Retiring.Enqueue(entry);
        }

        /// <summary>The removed computations whose last round has ended are released.</summary>
        private void StepRetiring(double now)
        {
            if (m_Retiring.Count == 0)
                return;
            // One retirement per frame with a budget; rotate unfinished work to prevent starvation.
            var count = m_BudgetTicks > 0 ? Math.Min(1, m_Retiring.Count) : m_Retiring.Count;
            for (var index = 0; index < count; index++)
            {
                if (m_Retiring.Count == 0 || m_Stopped)
                    break;
                var entry = m_Retiring.Dequeue();
                if (!entry.InCallback && TryFinishRetiringSafe(entry))
                {
                    Retire(entry);
                    continue;
                }
                m_Retiring.Enqueue(entry);

                var limit = m_Settings.stallWarnSeconds;
                if (entry.RetireReported || limit <= 0f || now - entry.RetiredAt < limit)
                    continue;
                entry.RetireReported = true;
                GameLog.Warn("Background: " + entry.Name + " was removed " + limit + " s ago and its last round is " +
                             "still running; it is released when that round ends.");
            }
        }

        /// <summary>
        /// Poll is non-blocking, but a completed Unity JobHandle must still be completed before its
        /// native resources are returned to the main thread. Never wait for a running round here.
        /// </summary>
        private bool TryFinishRetiring(Entry entry)
            => !entry.InCallback && entry.Poll(m_Pool) && entry.CompleteReady(m_Pool);

        private bool TryFinishRetiringSafe(Entry entry)
        {
            try { return TryFinishRetiring(entry); }
            catch (Exception exception)
            {
                GameLog.Error("Background: completing " + entry.Name + " before release failed.", exception);
                return false;
            }
        }

        /// <summary>The last round of a removed computation has ended: it is over and the computation is released.</summary>
        private void Retire(Entry entry)
        {
            entry.InFlight = false;
            entry.TakeFailure();
            Release(entry);
        }

        private void Release(Entry entry)
        {
            try
            {
                entry.Release();
            }
            catch (Exception exception)
            {
                GameLog.Error("Background: releasing the buffers of " + entry.Name + " failed.", exception);
            }
            finally
            {
                // A gone entry cannot be replaced before release (AddEntry refuses a retiring target), so a
                // single removal is enough; no identity lookup is needed.
                m_ByTarget.Remove(entry.Target);
            }
        }

        private void StepOnce()
        {
            if (m_Once.Count == 0)
                return;
            var count = m_BudgetTicks > 0 ? Math.Min(1, m_Once.Count) : m_Once.Count;
            for (var index = 0; index < count; index++)
            {
                if (m_Once.Count == 0 || m_Stopped)
                    break;
                var once = m_Once.Dequeue();
                if (!once.Jobs.IsCompleted)
                {
                    m_Once.Enqueue(once);
                    continue;
                }
                try
                {
                    once.Jobs.Complete();
                }
                catch (Exception exception)
                {
                    m_Once.Enqueue(once);
                    GameLog.Error("Background: completing a one-off job failed; ownership is retained.", exception);
                    continue;
                }
                try { once.Done(); }
                catch (Exception exception) { GameLog.Error("Background: a callback of a one-off job failed.", exception); }
            }
        }

        // ------------------------------------------------------------------ the parallel loop

        public int Slots => m_Pool.Capacity;

        public void For(int count, int chunk, Action<int, int> body)
        {
            if (body == null)
                throw new ArgumentNullException(nameof(body));
            if (count <= 0)
                return;
            var slot = m_Pool.CurrentSlot;
            if (slot < 0)
            {
                ForHere(count, body);
                return;
            }

            var job = m_ForJobs[slot];
            // A loop inside a loop on the same thread: a job of its own.
            if (job.InUse)
                job = new ForJob();
            job.InUse = true;
            Exception failure;
            try
            {
                job.Set(body);
                job.Arm(count, chunk);
                // High: the helpers are wanted now, the caller is already working.
                job.Launch(m_Pool, BackgroundPriority.High, Math.Min(job.Chunks, m_Pool.Workers) - 1);
                job.Drain(slot);
                job.Wait(m_Pool, -1);
            }
            finally
            {
                failure = job.TakeFailure();
                job.InUse = false;
            }

            if (failure != null)
                ExceptionDispatchInfo.Capture(failure).Throw();
        }

        /// <summary>Not on a pool thread: inline mode works here; anywhere else it is a mistake.</summary>
        private void ForHere(int count, Action<int, int> body)
        {
            if (!m_Inline)
                throw new InvalidOperationException(
                    "UniSpring Background: IBackgroundParallel.For is for a Compute running on the pool; it was " +
                    "called from another thread.");
            for (var index = 0; index < count; index++)
                body(index, 0);
        }

        // ------------------------------------------------------------------ settings

        public BackgroundSettings Current => m_Settings.Clone();

        public void Apply(BackgroundSettings settings)
        {
            AssertMainThread();
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));
            if (m_Stopped || m_Shared.IsStopping)
                throw new InvalidOperationException("UniSpring Background: the scheduler is stopping.");
            Use(settings);
        }

        private void Use(BackgroundSettings settings)
        {
            var next = settings.Clone();
            next.overrides = next.overrides ?? new BackgroundOverride[0];
            var inline = next.Inline || !m_Host.Threads;
            if (inline && !next.Inline)
                GameLog.Info("Background: this platform has no threads; the computations run inline.");
            // To inline: the rounds on the pool are waited for here and applied by the next step.
            if (inline && !m_Inline)
                WaitAll(TimeoutMs(next));
            m_Settings = next;
            m_BudgetTicks = BudgetTicks();
            m_Inline = inline;
            m_Shared.Inline = inline;
            m_Pool.Configure(next.workers, ThreadPriorityOf(next.threadPriority), next.lowEvery, next.normalEvery);
            if (next.jobWorkers >= 0)
                m_Host.SetJobWorkers(next.jobWorkers);
            for (var index = 0; index < m_Entries.Count; index++)
                Override(m_Entries[index]);
        }

        private static ThreadPriority ThreadPriorityOf(string name)
        {
            ThreadPriority priority;
            if (!string.IsNullOrEmpty(name) && Enum.TryParse(name, true, out priority) &&
                Enum.IsDefined(typeof(ThreadPriority), priority))
                return priority;
            if (!string.IsNullOrEmpty(name))
                GameLog.Warn("Background: unknown threadPriority '" + name + "'; BelowNormal is used.");
            return ThreadPriority.BelowNormal;
        }

        /// <summary>The entry's part of the settings' overrides (by its name); its own values when there is none.</summary>
        private void Override(Entry entry)
        {
            entry.Enabled = true;
            entry.EveryOverride = -1f;
            entry.PriorityOverride = -1;
            var overrides = m_Settings.overrides;
            for (var index = 0; index < overrides.Length; index++)
            {
                var item = overrides[index];
                if (item == null || !string.Equals(item.name, entry.Name, StringComparison.Ordinal))
                    continue;
                entry.Enabled = item.enabled;
                entry.EveryOverride = item.every;
                BackgroundPriority priority;
                if (!string.IsNullOrEmpty(item.priority) && Enum.TryParse(item.priority, true, out priority))
                    entry.PriorityOverride = (int)priority;
            }

            entry.Stat.Enabled = entry.Enabled;
        }

        private int TimeoutMs() => TimeoutMs(m_Settings);

        private static int TimeoutMs(BackgroundSettings settings)
        {
            var seconds = settings != null ? settings.shutdownTimeoutSeconds : 5f;
            if (float.IsNaN(seconds) || seconds <= 0f)
                return 0;
            return seconds >= int.MaxValue / 1000f || float.IsInfinity(seconds)
                ? int.MaxValue : (int)(seconds * 1000f);
        }

        // ------------------------------------------------------------------ statistics

        public int Count => m_Entries.Count;

        public BackgroundStat Get(int index) => Stat(m_Entries[index]);

        public bool TryGet(string name, out BackgroundStat stat)
        {
            for (var index = 0; index < m_Entries.Count; index++)
            {
                if (!string.Equals(m_Entries[index].Name, name, StringComparison.Ordinal))
                    continue;
                stat = Stat(m_Entries[index]);
                return true;
            }

            stat = default(BackgroundStat);
            return false;
        }

        private BackgroundStat Stat(Entry entry)
        {
            var stat = entry.Stat;
            stat.InFlight = entry.InFlight;
            stat.Enabled = entry.Enabled;
            stat.SinceAppliedSeconds = Math.Max(0.0, m_Host.Now - entry.AppliedAt);
            return stat;
        }

        BackgroundPoolStat IBackgroundStats.Pool
        {
            get
            {
                var now = Stopwatch.GetTimestamp();
                var busy = m_Pool.BusyTicks;
                var workers = m_Pool.Workers;
                var wall = (now - m_StatAt) * (long)Math.Max(1, workers);
                var share = wall > 0 ? (float)(busy - m_StatBusyTicks) / wall : 0f;
                m_StatAt = now;
                m_StatBusyTicks = busy;
                return new BackgroundPoolStat
                {
                    Workers = workers,
                    Threads = m_Pool.Threads,
                    Busy = m_Pool.Busy,
                    QueuedHigh = m_Pool.Queued(BackgroundPriority.High),
                    QueuedNormal = m_Pool.Queued(BackgroundPriority.Normal),
                    QueuedLow = m_Pool.Queued(BackgroundPriority.Low),
                    BusyShare = share < 0f ? 0f : (share > 1f ? 1f : share),
                    Inline = m_Inline
                };
            }
        }

        private static float Ms(long ticks) => (float)(ticks * 1000.0 / Stopwatch.Frequency);

        private static void Smooth(ref float last, ref float average, float value)
        {
            last = value;
            average = average <= 0f ? value : average + (value - average) * 0.1f;
        }

        // ------------------------------------------------------------------ the end

        /// <summary>
        /// The container stops: every round is cancelled and waited for (one timeout for all), nothing is applied,
        /// the buffers go and the pool's threads end.
        /// </summary>
        public void Stop()
        {
            AssertMainThread();
            if (m_Stopped)
                return;
            var watch = Stopwatch.StartNew();
            var timeout = TimeoutMs();
            m_Stopped = true;
            m_Next = null;
            m_Shared.Stop();
            m_Pool.Close();
            for (var index = 0; index < m_Entries.Count; index++)
            {
                m_Entries[index].Cancelled = true;
                if (m_Entries[index].InFlight && !m_Entries[index].InCallback)
                    m_Entries[index].CancelWork(m_Pool);
            }
            var late = WaitAll(Left(watch, timeout));
            if (late != null)
                GameLog.Warn("Background: still working when the container stopped: " + late + ".");
            var entries = m_Entries.ToArray();
            m_Entries.Clear();
            for (var index = 0; index < entries.Length; index++)
                entries[index].Gone = true;
            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                if (!entry.InFlight && !entry.InCallback && TryFinishRetiringSafe(entry))
                {
                    if (Left(watch, timeout) > 0)
                        Release(entry);
                    else
                        BackgroundLoop.RetireLater(entry, m_Pool);
                }
                else
                    BackgroundLoop.RetireLater(entry, m_Pool);
            }

            foreach (var entry in m_Retiring)
            {
                if (entry.InCallback || Left(watch, timeout) == 0)
                    BackgroundLoop.RetireLater(entry, m_Pool);
                else if (entry.InFlight ? TryWait(entry, Left(watch, timeout)) : TryFinishRetiringSafe(entry))
                    Retire(entry);
                else
                {
                    BackgroundLoop.RetireLater(entry, m_Pool);
                    GameLog.Warn("Background: still working when the container stopped: " + entry.Name +
                                 " (removed earlier); it is not released.");
                }
            }

            m_Retiring.Clear();
            foreach (var once in m_Once)
            {
                if (Left(watch, timeout) == 0)
                {
                    BackgroundLoop.RetireLater(once.Jobs, once.Cleanup);
                    continue;
                }
                if (!TryWait(once.Jobs, Left(watch, timeout)))
                {
                    BackgroundLoop.RetireLater(once.Jobs, once.Cleanup);
                    GameLog.Warn("Background: one-off jobs were still running when the container stopped.");
                }
                else
                    CleanOneOff(once.Cleanup);
            }

            m_Once.Clear();
            var poolLeft = Left(watch, timeout);
            if (!m_Pool.Stop(poolLeft))
                GameLog.Warn("Background: a pool thread was still working when the pool stopped.");
        }

        /// <summary>Waits for every round in flight; the names of those that did not end in time, or null.</summary>
        private string WaitAll(int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            string late = null;
            for (var index = 0; index < m_Entries.Count; index++)
            {
                var entry = m_Entries[index];
                if (!entry.InFlight || entry.InCallback)
                    continue;
                if (TryWait(entry, Left(watch, timeoutMs)))
                {
                    // Stopping: the round is over and never applied. Otherwise it stays in flight for the next step.
                    entry.InFlight = !m_Stopped;
                    continue;
                }

                late = late == null ? entry.Name : late + ", " + entry.Name;
            }

            return late;
        }

        private static int Left(Stopwatch watch, int timeoutMs)
            => (int)Math.Max(0L, (long)timeoutMs - watch.ElapsedMilliseconds);

        private bool TryWait(Entry entry, int remaining)
        {
            try { return entry.Wait(m_Pool, remaining); }
            catch (Exception exception)
            {
                GameLog.Error("Background: completing " + entry.Name + " at shutdown failed; resources are retained.", exception);
                return false;
            }
        }

        private static bool TryWait(JobHandle jobs, int remaining)
        {
            try { return JobWait.For(jobs, remaining); }
            catch (Exception exception)
            {
                GameLog.Error("Background: completing one-off jobs at shutdown failed; resources are retained.", exception);
                return false;
            }
        }

        private static void CleanOneOff(Action cleanup)
        {
            if (cleanup == null)
                return;
            try { cleanup(); }
            catch (Exception exception) { GameLog.Error("Background: one-off shutdown cleanup failed.", exception); }
        }

        private void Remove(Entry entry)
        {
            AssertMainThread();
            if (entry.Bean)
                return;
            Drop(entry);
        }

        private void AssertMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId == m_MainThread)
                return;
            throw new InvalidOperationException(
                "UniSpring Background: the scheduler is used on the thread it was made on (the main thread).");
        }

        private sealed class Registration : IDisposable
        {
            private BackgroundScheduler m_Owner;
            private readonly Entry m_Entry;

            public Registration(BackgroundScheduler owner, Entry entry)
            {
                m_Owner = owner;
                m_Entry = entry;
            }

            public void Dispose()
            {
                var owner = m_Owner;
                m_Owner = null;
                if (owner != null)
                    owner.Remove(m_Entry);
            }
        }
    }

    /// <summary>Makes the entry of a computation from the interface it implements.</summary>
    internal static class EntryFactory
    {
        public static Entry Create(object computation, int slots)
        {
            var type = computation.GetType();
            var options = (BackgroundAttribute)Attribute.GetCustomAttribute(type, typeof(BackgroundAttribute), true);
            if (options == null)
                throw new InvalidOperationException(
                    "UniSpring Background: " + type.FullName + " has no [Background] attribute.");

            Type simple = null;
            Type each = null;
            var forms = computation is IBackgroundJob ? 1 : 0;
            foreach (var contract in type.GetInterfaces())
            {
                if (!contract.IsGenericType)
                    continue;
                var definition = contract.GetGenericTypeDefinition();
                if (definition == typeof(IBackground<,>))
                {
                    simple = contract;
                    forms++;
                }
                else if (definition == typeof(IBackgroundEach<,,>))
                {
                    each = contract;
                    forms++;
                }
            }

            if (forms != 1)
                throw new InvalidOperationException(
                    "UniSpring Background: " + type.FullName + " must implement exactly one of IBackground<,>, " +
                    "IBackgroundEach<,,> and IBackgroundJob (it implements " + forms + ").");

            if (simple != null)
                return (Entry)Activator.CreateInstance(
                    typeof(SimpleEntry<,>).MakeGenericType(simple.GetGenericArguments()), computation, options);
            if (each != null)
                return (Entry)Activator.CreateInstance(
                    typeof(EachEntry<,,>).MakeGenericType(each.GetGenericArguments()), computation, options, slots);
            return new JobEntry(computation, options);
        }
    }
}
