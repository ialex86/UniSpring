using System;
using Unity.Jobs;

namespace UniSpring.Background
{
    /// <summary>Which of the pool's queues a computation's work waits in.</summary>
    public enum BackgroundPriority
    {
        /// <summary>Taken before everything else, and applied even when the frame's apply budget is spent.</summary>
        High = 0,
        Normal = 1,

        /// <summary>Taken when nothing else waits (and every few hand-outs, so it never starves).</summary>
        Low = 2
    }

    /// <summary>What happens to a computation after one of its steps throws.</summary>
    public enum BackgroundFailure
    {
        /// <summary>The round is dropped and not applied; the computation goes on with its next round.</summary>
        Keep = 0,

        /// <summary>The computation is removed (see <see cref="IBackgroundStopped"/>).</summary>
        Stop = 1
    }

    /// <summary>
    /// Declares a background computation: a class that implements <see cref="IBackground{TInput,TOutput}"/>,
    /// <see cref="IBackgroundEach{TInput,TOutput,TWorker}"/> or <see cref="IBackgroundJob"/>. The container finds
    /// application beans by it; an <c>AutowiredMonoBehaviour</c> joins when it is injected and leaves when it is
    /// destroyed. The class holds no code of the mechanism: when a round is sent, when its result is taken and
    /// what happens when it fails are decided by the scheduler.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
    public sealed class BackgroundAttribute : Attribute
    {
        /// <summary>
        /// Real seconds at least between the starts of two rounds; 0: a new round as soon as the last is applied.
        /// A computation whose pace depends on settings implements <see cref="IBackgroundPace"/> instead.
        /// </summary>
        public float Every { get; set; }

        public BackgroundPriority Priority { get; set; } = BackgroundPriority.Normal;

        public BackgroundFailure OnFailure { get; set; } = BackgroundFailure.Keep;

        /// <summary>
        /// Two output buffers, alternated: the one given to the last Apply stays untouched until the next Apply
        /// (a renderer draws the last result while the next one is worked out).
        /// </summary>
        public bool KeepOutput { get; set; }

        /// <summary>Elements one worker takes in a row (<see cref="IBackgroundEach{TInput,TOutput,TWorker}"/>).</summary>
        public int Chunk { get; set; } = 16;

        /// <summary>The name in logs, the profiler, the statistics and the settings' overrides; the class name by default.</summary>
        public string Name { get; set; }
    }

    /// <summary>What every background computation is: found by the container through this interface.</summary>
    public interface IBackgroundComputation
    {
    }

    /// <summary>
    /// A computation in rounds. The buffers are made once by the scheduler and reused; only they travel between
    /// the threads.
    /// </summary>
    public interface IBackground<TInput, TOutput> : IBackgroundComputation
        where TInput : class
        where TOutput : class
    {
        /// <summary>
        /// Main thread: the only place that reads live objects and Unity; fills <paramref name="input"/>. False:
        /// nothing to work out now (no round starts; asked again on the next frame).
        /// </summary>
        bool Gather(TInput input);

        /// <summary>A pool thread: reads <paramref name="input"/> and immutable data, writes <paramref name="output"/>. No Unity, no live objects.</summary>
        void Compute(TInput input, TOutput output);

        /// <summary>Main thread, a later frame: applies the result (after checking it is not stale).</summary>
        void Apply(TOutput output);
    }

    /// <summary>
    /// A computation over elements, split between the pool's threads by the scheduler: each thread takes
    /// <see cref="BackgroundAttribute.Chunk"/> elements in a row with a context of its own.
    /// </summary>
    public interface IBackgroundEach<TInput, TOutput, TWorker> : IBackgroundComputation
        where TInput : class
        where TOutput : class
        where TWorker : class
    {
        /// <summary>Main thread; as <see cref="IBackground{TInput,TOutput}.Gather"/>.</summary>
        bool Gather(TInput input);

        /// <summary>
        /// Main thread, after a true <see cref="Gather"/>: the elements of this round. The place to size
        /// <paramref name="output"/> for them: the threads write its elements side by side and cannot grow it.
        /// </summary>
        int Count(TInput input, TOutput output);

        /// <summary>Main thread: one thread's context (its buffers, its random); made once per thread and reused.</summary>
        TWorker CreateWorker();

        /// <summary>
        /// A pool thread: one element. Writes only this element's part of <paramref name="output"/>. An exception
        /// fails this element only (<see cref="RoundReport.Failed"/>).
        /// </summary>
        void Compute(TInput input, TOutput output, int index, TWorker worker);

        /// <summary>Main thread, a later frame.</summary>
        void Apply(TOutput output, RoundReport report);
    }

    /// <summary>A computation as Unity jobs (Burst): its native arrays are its own.</summary>
    public interface IBackgroundJob : IBackgroundComputation
    {
        /// <summary>Main thread; false: no round now.</summary>
        bool Gather();

        /// <summary>Main thread: schedules the jobs of this round.</summary>
        JobHandle Schedule();

        /// <summary>Main thread, once the jobs are done.</summary>
        void Apply();
    }

    /// <summary>Makes the buffers when a constructor without parameters is not enough (a size, a dependency).</summary>
    public interface IBackgroundBuffers<TInput, TOutput>
        where TInput : class
        where TOutput : class
    {
        TInput CreateInput();

        TOutput CreateOutput();
    }

    /// <summary>A pace that changes while the game runs (a setting, a table): read before every round.</summary>
    public interface IBackgroundPace
    {
        /// <summary>Real seconds at least between the starts of two rounds.</summary>
        float Every { get; }
    }

    /// <summary>Told on the main thread when <see cref="BackgroundFailure.Stop"/> removed the computation.</summary>
    public interface IBackgroundStopped
    {
        void OnStopped(Exception failure);
    }

    /// <summary>
    /// Told on the main thread when the computation has left the scheduler and no work of it runs any more: the
    /// place to free what its rounds used (native arrays, pooled buffers). A component is told at the first step
    /// after Unity destroyed it — so free such memory here, not in <c>OnDestroy</c>, where a round may still be
    /// in flight. A round missing the shutdown deadline is released later on the main thread once its work
    /// really ends; a permanently stuck round cannot be released safely.
    /// </summary>
    public interface IBackgroundReleased
    {
        void OnReleased();
    }

    /// <summary>What went wrong in a round over elements.</summary>
    public readonly struct RoundReport
    {
        private readonly bool[] m_Failed;
        private readonly int m_Count;

        internal RoundReport(bool[] failed, int count, int failedCount)
        {
            m_Failed = failed;
            m_Count = count;
            FailedCount = failedCount;
        }

        /// <summary>Elements of the round.</summary>
        public int Count => m_Count;

        /// <summary>Elements whose Compute threw.</summary>
        public int FailedCount { get; }

        /// <summary>The element's Compute threw: its part of the output is not to be applied.</summary>
        public bool Failed(int index) => m_Failed != null && index >= 0 && index < m_Count && m_Failed[index];
    }

    /// <summary>Adds computations the container does not find by itself, and one-off jobs.</summary>
    public interface IBackgroundRegistry
    {
        /// <summary>
        /// Runs <paramref name="computation"/> (a class with <see cref="BackgroundAttribute"/>) until the result is
        /// disposed: its round in flight is cancelled without blocking the frame, never applied, and its buffers
        /// are released when all work has really ended.
        /// </summary>
        IDisposable Add(object computation);

        /// <summary>
        /// On a normal frame <paramref name="done"/> owns the finished job's resources. After shutdown, only
        /// <paramref name="cleanup"/> runs on the main thread after Complete; it must not use the stopped container.
        /// The callbacks are mutually exclusive. Pass cleanup for native buffers that must be disposed even
        /// when their job completes after the container stops; omit it for jobs without owned resources.
        /// </summary>
        void Once(JobHandle jobs, Action done, Action cleanup = null);
    }

    /// <summary>What a computation may ask about its own rounds.</summary>
    public interface IBackgroundRounds
    {
        /// <summary>Main thread: the round in flight is not applied (the world it was gathered from is gone).</summary>
        void Discard(object computation);

        /// <summary>Main thread: a round starts as soon as it may, not waiting for the pace.</summary>
        void Request(object computation);

        /// <summary>Main thread: real seconds since a round was last applied (since it joined, before the first).</summary>
        double SinceApplied(object computation);

        /// <summary>Any thread: the round being worked out is not wanted any more; a long Compute returns early.</summary>
        bool IsCancelled(object computation);
    }

    /// <summary>A loop split between the pool's threads, for a Compute that works in several passes.</summary>
    public interface IBackgroundParallel
    {
        /// <summary>
        /// Worker slots: <c>worker</c> in <see cref="For"/> is below this, for the whole run of the application
        /// (size per-thread buffers by it).
        /// </summary>
        int Slots { get; }

        /// <summary>
        /// Calls <paramref name="body"/>(index, worker) for every index below <paramref name="count"/>,
        /// <paramref name="chunk"/> in a row per thread, and returns when all are done; the calling thread takes
        /// part. Only from a Compute (in inline mode it runs here, one by one). The first exception is rethrown.
        /// </summary>
        void For(int count, int chunk, Action<int, int> body);
    }

    /// <summary>The settings of the pool and the scheduler, changed while the game runs.</summary>
    public interface IBackgroundSettings
    {
        /// <summary>A copy of the settings in force.</summary>
        BackgroundSettings Current { get; }

        /// <summary>Main thread: puts <paramref name="settings"/> in force; rounds in flight are not lost.</summary>
        void Apply(BackgroundSettings settings);
    }

    /// <summary>One computation's numbers (milliseconds, main thread unless said).</summary>
    public struct BackgroundStat
    {
        public string Name;
        public long Rounds;
        public float LastGatherMs;
        public float GatherMs;

        /// <summary>On the pool: the sum over its threads for a computation over elements.</summary>
        public float LastComputeMs;
        public float ComputeMs;
        public float LastApplyMs;
        public float ApplyMs;

        /// <summary>Frames from a round's start to its Apply (the last round).</summary>
        public int LatencyFrames;
        public long Failures;

        /// <summary>Gathers and applies put off to a later frame by the frame budget.</summary>
        public long Deferred;
        public double SinceAppliedSeconds;
        public bool InFlight;
        public bool Enabled;
    }

    /// <summary>The pool's numbers.</summary>
    public struct BackgroundPoolStat
    {
        public int Workers;
        public int Threads;
        public int Busy;
        public int QueuedHigh;
        public int QueuedNormal;
        public int QueuedLow;

        /// <summary>Share of the workers' time spent working since the last time this was read (0..1).</summary>
        public float BusyShare;
        public bool Inline;
    }

    /// <summary>Read on the main thread; nothing here allocates.</summary>
    public interface IBackgroundStats
    {
        int Count { get; }

        BackgroundStat Get(int index);

        bool TryGet(string name, out BackgroundStat stat);

        BackgroundPoolStat Pool { get; }
    }
}
