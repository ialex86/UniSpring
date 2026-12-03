using System;
using System.Diagnostics;
using System.Threading;
using Unity.Jobs;
using Unity.Profiling;
using Unity.Profiling.LowLevel;

namespace UniSpring.Background.Internal
{
    /// <summary>
    /// One computation as the scheduler sees it: its options, the state of its round and its numbers. The
    /// subclasses know the computation's form (plain, over elements, jobs) and own its buffers.
    /// </summary>
    internal abstract class Entry
    {
        protected Entry(object target, BackgroundAttribute options)
        {
            Target = target;
            Options = options;
            Name = string.IsNullOrEmpty(options.Name) ? target.GetType().Name : options.Name;
            Pace = target as IBackgroundPace;
            Stopped = target as IBackgroundStopped;
            GatherMarker = Marker("Background.Gather " + Name);
            ComputeMarker = Marker("Background.Compute " + Name);
            ApplyMarker = Marker("Background.Apply " + Name);
            Stat.Name = Name;
            Stat.Enabled = true;
        }

        public readonly object Target;
        public readonly BackgroundAttribute Options;
        public readonly string Name;
        public readonly IBackgroundPace Pace;
        public readonly IBackgroundStopped Stopped;
        public readonly ProfilerMarker GatherMarker;
        public readonly ProfilerMarker ComputeMarker;
        public readonly ProfilerMarker ApplyMarker;

        /// <summary>Added by the container (a bean): it leaves with the container, not by a registration.</summary>
        public bool Bean;

        // The round (main thread).
        public bool InFlight;
        public bool Gone;
        public bool Released;
        public bool InCallback;
        public bool Requested;
        public bool DiscardRound;
        public bool StallReported;

        /// <summary>Removed while a round was in flight: released once that round's work has ended.</summary>
        public double RetiredAt;
        public bool RetireReported;
        public bool Started;
        public double StartedAt;
        public double AppliedAt;
        public long StartedFrame;
        public int FramesInFlight;

        /// <summary>The round is not wanted any more; read by the workers.</summary>
        public volatile bool Cancelled;

        // The settings' overrides (main thread).
        public bool Enabled = true;
        public float EveryOverride = -1f;
        public int PriorityOverride = -1;

        // Failures (main thread).
        public double NextReport;
        public int Suppressed;

        public BackgroundStat Stat;

        /// <summary>Written by the workers while a round is in flight, read after it.</summary>
        protected long m_ComputeTicks;

        public long ComputeTicks => Interlocked.Read(ref m_ComputeTicks);

        public BackgroundPriority Priority
            => PriorityOverride >= 0 ? (BackgroundPriority)PriorityOverride : Options.Priority;

        public float Every
        {
            get
            {
                if (EveryOverride >= 0f)
                    return EveryOverride;
                var every = Pace != null ? Pace.Every : Options.Every;
                return every > 0f ? every : 0f;
            }
        }

        public virtual bool UsesJobs => false;

        /// <summary>Main thread: the computation's Gather (and, over elements, its count).</summary>
        public abstract bool Gather();

        /// <summary>Main thread: hands the round's work to the pool (or schedules its jobs).</summary>
        public abstract void Launch(WorkerPool pool);

        /// <summary>Main thread, inline mode: the round's work here and now.</summary>
        public abstract void RunInline();

        /// <summary>The round's work is done (never waits).</summary>
        public abstract bool Poll(WorkerPool pool);

        /// <summary>
        /// Main thread after Poll: acquire completed work's ownership without waiting. Managed work is published
        /// by its completion lock; Unity jobs must explicitly Complete their handle before any native access.
        /// </summary>
        public virtual bool CompleteReady(WorkerPool pool) => true;

        /// <summary>Waits for the round's work; false when the time ran out.</summary>
        public abstract bool Wait(WorkerPool pool, int timeoutMs);

        /// <summary>Removes waiting copies when possible; running work completes cooperatively.</summary>
        public virtual void CancelWork(WorkerPool pool) { }

        /// <summary>What the round's work failed with as a whole (null: it did not); cleared.</summary>
        public abstract Exception TakeFailure();

        /// <summary>Main thread: the computation's Apply.</summary>
        public abstract void Apply();

        /// <summary>The computation is removed and no work of it runs: its buffers go, then it is told.</summary>
        public void Release()
        {
            if (Released)
                return;
            Released = true;
            try
            {
                ReleaseBuffers();
            }
            finally
            {
                var released = Target as IBackgroundReleased;
                if (released != null)
                    released.OnReleased();
            }
        }

        protected abstract void ReleaseBuffers();

        /// <summary>A marker that is there in release builds too.</summary>
        private static ProfilerMarker Marker(string name)
            => new ProfilerMarker(ProfilerCategory.Scripts, name, MarkerFlags.AvailabilityNonDevelopment);

        protected static void Dispose(object buffer)
        {
            var disposable = buffer as IDisposable;
            if (disposable != null)
                disposable.Dispose();
        }

        /// <summary>
        /// Main thread, before the first Gather (not when the computation joins: a component joins before its own
        /// initialization ran): the input, and the outputs into <paramref name="outputs"/>. From the computation's
        /// <see cref="IBackgroundBuffers{TInput,TOutput}"/> when it has one, else by the constructor without
        /// parameters.
        /// </summary>
        protected TInput MakeBuffers<TInput, TOutput>(TOutput[] outputs)
            where TInput : class
            where TOutput : class
        {
            var buffers = Target as IBackgroundBuffers<TInput, TOutput>;
            var input = buffers != null ? buffers.CreateInput() : Make<TInput>();
            for (var index = 0; index < outputs.Length; index++)
                outputs[index] = buffers != null ? buffers.CreateOutput() : Make<TOutput>();
            if (input == null || Array.IndexOf(outputs, null) >= 0)
                throw new InvalidOperationException("UniSpring Background: " + Name + " made no buffer.");
            return input;
        }

        private static T Make<T>() where T : class => (T)Activator.CreateInstance(typeof(T), true);
    }

    /// <summary><see cref="IBackground{TInput,TOutput}"/>: one piece of work a round.</summary>
    internal sealed class SimpleEntry<TInput, TOutput> : Entry, IPoolWork
        where TInput : class
        where TOutput : class
    {
        private readonly IBackground<TInput, TOutput> m_Computation;
        private readonly object m_Lock = new object();
        private readonly TOutput[] m_Outputs;
        private TInput m_Input;
        private int m_Writing;
        private bool m_Done = true;
        private Exception m_Failure;

        public SimpleEntry(object target, BackgroundAttribute options) : base(target, options)
        {
            m_Computation = (IBackground<TInput, TOutput>)target;
            m_Outputs = new TOutput[options.KeepOutput ? 2 : 1];
        }

        public override bool Gather()
        {
            if (m_Input == null)
                m_Input = MakeBuffers<TInput, TOutput>(m_Outputs);
            return m_Computation.Gather(m_Input);
        }

        public override void Launch(WorkerPool pool)
        {
            Arm();
            pool.Enqueue(this, Priority);
        }

        public override void RunInline()
        {
            Arm();
            Run(0);
        }

        private void Arm()
        {
            m_Failure = null;
            m_ComputeTicks = 0;
            lock (m_Lock)
                m_Done = false;
        }

        public void Run(int worker)
        {
            var started = Stopwatch.GetTimestamp();
            ComputeMarker.Begin();
            try
            {
                if (!Cancelled)
                    m_Computation.Compute(m_Input, m_Outputs[m_Writing]);
            }
            catch (Exception exception)
            {
                m_Failure = exception;
            }
            finally
            {
                ComputeMarker.End();
                Interlocked.Exchange(ref m_ComputeTicks, Stopwatch.GetTimestamp() - started);
                lock (m_Lock)
                {
                    m_Done = true;
                    Monitor.PulseAll(m_Lock);
                }
            }
        }

        public override bool Poll(WorkerPool pool)
        {
            lock (m_Lock)
                return m_Done;
        }

        public override void CancelWork(WorkerPool pool)
        {
            if (pool.Withdraw(this) > 0)
                Dropped();
        }

        /// <summary>The stopped pool dropped the round before it ran: it is over, and never applied.</summary>
        public void Dropped()
        {
            Cancelled = true;
            lock (m_Lock)
            {
                m_Done = true;
                Monitor.PulseAll(m_Lock);
            }
        }

        public override bool Wait(WorkerPool pool, int timeoutMs)
        {
            // Work no thread picked up yet never runs: nothing to wait for.
            if (pool.Withdraw(this) > 0)
            {
                lock (m_Lock)
                    m_Done = true;
                return true;
            }

            var watch = Stopwatch.StartNew();
            lock (m_Lock)
            {
                while (!m_Done)
                {
                    var left = timeoutMs < 0 ? Timeout.Infinite : timeoutMs - (int)watch.ElapsedMilliseconds;
                    if (timeoutMs >= 0 && left <= 0)
                        return false;
                    Monitor.Wait(m_Lock, left);
                }
            }

            return true;
        }

        public override Exception TakeFailure()
        {
            var failure = m_Failure;
            m_Failure = null;
            return failure;
        }

        public override void Apply()
        {
            var output = m_Outputs[m_Writing];
            // The applied buffer stays as it is until the next Apply: the next round writes the other one.
            m_Writing = (m_Writing + 1) % m_Outputs.Length;
            m_Computation.Apply(output);
        }

        protected override void ReleaseBuffers()
        {
            Dispose(m_Input);
            for (var index = 0; index < m_Outputs.Length; index++)
                Dispose(m_Outputs[index]);
        }
    }

    /// <summary><see cref="IBackgroundEach{TInput,TOutput,TWorker}"/>: the elements in chunks over the pool's threads.</summary>
    internal sealed class EachEntry<TInput, TOutput, TWorker> : Entry, IElementFailures
        where TInput : class
        where TOutput : class
        where TWorker : class
    {
        private readonly IBackgroundEach<TInput, TOutput, TWorker> m_Computation;
        private readonly Job m_Job;
        private readonly TOutput[] m_Outputs;
        private readonly TWorker[] m_Workers;
        private TInput m_Input;
        private bool[] m_Failed = new bool[0];
        private int m_Writing;
        private int m_Count;
        private int m_FailedCount;
        private Exception m_Failure;

        public EachEntry(object target, BackgroundAttribute options, int slots) : base(target, options)
        {
            m_Computation = (IBackgroundEach<TInput, TOutput, TWorker>)target;
            m_Outputs = new TOutput[options.KeepOutput ? 2 : 1];
            m_Workers = new TWorker[Math.Max(1, slots)];
            m_Job = new Job(this);
        }

        public override bool Gather()
        {
            if (m_Input == null)
                m_Input = MakeBuffers<TInput, TOutput>(m_Outputs);
            if (!m_Computation.Gather(m_Input))
                return false;
            m_Count = Math.Max(0, m_Computation.Count(m_Input, m_Outputs[m_Writing]));
            return true;
        }

        public override void Launch(WorkerPool pool)
        {
            Arm();
            var copies = Math.Min(m_Job.Chunks, pool.Workers);
            for (var slot = 0; slot < pool.Capacity; slot++)
                Worker(slot);
            m_Job.Launch(pool, Priority, copies);
        }

        public override void RunInline()
        {
            Arm();
            Worker(0);
            m_Job.Drain(0);
        }

        private void Arm()
        {
            if (m_Failed.Length < m_Count)
                m_Failed = new bool[Math.Max(m_Count, m_Failed.Length * 2)];
            else
                Array.Clear(m_Failed, 0, m_Count);
            m_FailedCount = 0;
            m_Failure = null;
            m_ComputeTicks = 0;
            m_Job.Arm(m_Count, Options.Chunk);
        }

        /// <summary>Main thread: the slot's context, made the first time the slot may work.</summary>
        private void Worker(int slot)
        {
            if (m_Workers[slot] != null)
                return;
            m_Workers[slot] = m_Computation.CreateWorker();
            if (m_Workers[slot] == null)
                throw new InvalidOperationException("UniSpring Background: " + Name + ".CreateWorker returned null.");
        }

        private void Execute(int index, int worker)
        {
            if (Cancelled)
                return;
            var started = Stopwatch.GetTimestamp();
            try
            {
                m_Computation.Compute(m_Input, m_Outputs[m_Writing], index, m_Workers[worker]);
            }
            catch (Exception exception)
            {
                m_Failed[index] = true;
                Interlocked.Increment(ref m_FailedCount);
                Interlocked.CompareExchange(ref m_Failure, exception, null);
            }

            Interlocked.Add(ref m_ComputeTicks, Stopwatch.GetTimestamp() - started);
        }

        public override bool Poll(WorkerPool pool) => m_Job.Poll(pool);

        public override void CancelWork(WorkerPool pool) => m_Job.Cancel(pool);

        public override bool Wait(WorkerPool pool, int timeoutMs) => m_Job.Wait(pool, timeoutMs);

        /// <summary>An element's failure does not fail the round: it is in the report (and still counted and logged).</summary>
        public override Exception TakeFailure() => null;

        /// <summary>The first exception of the round's elements, for the log; cleared.</summary>
        public Exception TakeElementFailure()
        {
            var failure = m_Failure;
            m_Failure = null;
            return failure;
        }

        public int FailedCount => m_FailedCount;

        public override void Apply()
        {
            var output = m_Outputs[m_Writing];
            m_Writing = (m_Writing + 1) % m_Outputs.Length;
            m_Computation.Apply(output, new RoundReport(m_Failed, m_Count, m_FailedCount));
        }

        protected override void ReleaseBuffers()
        {
            Dispose(m_Input);
            for (var index = 0; index < m_Outputs.Length; index++)
                Dispose(m_Outputs[index]);
            for (var index = 0; index < m_Workers.Length; index++)
                Dispose(m_Workers[index]);
        }

        private sealed class Job : ChunkJob
        {
            private readonly EachEntry<TInput, TOutput, TWorker> m_Owner;

            public Job(EachEntry<TInput, TOutput, TWorker> owner)
            {
                m_Owner = owner;
            }

            protected override void Execute(int index, int worker) => m_Owner.Execute(index, worker);
        }
    }

    /// <summary>Waiting for Unity jobs with a limit (main thread).</summary>
    internal static class JobWait
    {
        /// <summary>
        /// Completes <paramref name="jobs"/> once they are done; false, leaving them running, when
        /// <paramref name="timeoutMs"/> ran out first. Below zero: no limit.
        /// </summary>
        public static bool For(JobHandle jobs, int timeoutMs)
        {
            if (timeoutMs < 0)
            {
                jobs.Complete();
                return true;
            }

            JobHandle.ScheduleBatchedJobs();
            var watch = Stopwatch.StartNew();
            while (!jobs.IsCompleted)
            {
                if (watch.ElapsedMilliseconds >= timeoutMs)
                    return false;
                Thread.Sleep(1);
            }

            jobs.Complete();
            return true;
        }
    }

    /// <summary>An entry whose elements may fail one by one.</summary>
    internal interface IElementFailures
    {
        int FailedCount { get; }

        Exception TakeElementFailure();
    }

    /// <summary><see cref="IBackgroundJob"/>: the round is Unity jobs.</summary>
    internal sealed class JobEntry : Entry
    {
        private readonly IBackgroundJob m_Computation;
        private JobHandle m_Handle;
        private bool m_Scheduled;

        public JobEntry(object target, BackgroundAttribute options) : base(target, options)
        {
            m_Computation = (IBackgroundJob)target;
        }

        public override bool UsesJobs => true;

        public override bool Gather() => m_Computation.Gather();

        public override void Launch(WorkerPool pool)
        {
            m_Handle = m_Computation.Schedule();
            m_Scheduled = true;
        }

        public override void RunInline()
        {
            Launch(null);
            m_Handle.Complete();
            m_Scheduled = false;
        }

        public override bool Poll(WorkerPool pool) => !m_Scheduled || m_Handle.IsCompleted;

        public override bool CompleteReady(WorkerPool pool)
        {
            if (!m_Scheduled)
                return true;
            if (!m_Handle.IsCompleted)
                return false;
            // Poll already established completion: do not construct a Stopwatch or reschedule batched jobs
            // for each frame's finished job. Complete is still required for native safety handles.
            m_Handle.Complete();
            m_Scheduled = false;
            return true;
        }

        /// <summary>
        /// Unity cannot wait for jobs with a limit, so the handle is watched until it is done or the time runs out;
        /// only then is it completed. False: the jobs are still running (and their arrays still in use).
        /// </summary>
        public override bool Wait(WorkerPool pool, int timeoutMs)
        {
            if (!m_Scheduled)
                return true;
            if (!JobWait.For(m_Handle, timeoutMs))
                return false;
            m_Scheduled = false;
            return true;
        }

        public override Exception TakeFailure()
        {
            if (!m_Scheduled)
                return null;
            m_Scheduled = false;
            // Completed already: this only hands the jobs' safety handles back.
            m_Handle.Complete();
            return null;
        }

        public override void Apply() => m_Computation.Apply();

        protected override void ReleaseBuffers()
        {
        }
    }
}
