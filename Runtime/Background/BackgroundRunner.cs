using System;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;

namespace UniSpring.Background
{
    /// <summary>
    /// The background computations' place in the container: finds the application beans that are computations,
    /// takes in every injected <c>AutowiredMonoBehaviour</c> that is one, steps the scheduler early in every frame
    /// (before the scripts' Update) and stops it with the container. Everything a bean may ask of the mechanism is
    /// injected through its interfaces.
    /// </summary>
    [Component]
    [Order(-790)]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class BackgroundRunner :
        ILifecycle, IAutowireListener,
        IBackgroundRegistry, IBackgroundRounds, IBackgroundParallel, IBackgroundSettings, IBackgroundStats
    {
        private readonly ApplicationContext m_Context;
        private readonly BackgroundScheduler m_Scheduler;

        public BackgroundRunner(ApplicationContext context, BackgroundShared shared, BackgroundSettings settings)
        {
            m_Context = context ?? throw new ArgumentNullException(nameof(context));
            m_Scheduler = new BackgroundScheduler(shared, settings, new UnityHost());
        }

        internal BackgroundScheduler Scheduler => m_Scheduler;

        public void Start()
        {
            var beans = m_Context.GetAllInScope(typeof(IBackgroundComputation));
            for (var index = 0; index < beans.Count; index++)
                m_Scheduler.AddBean(beans[index]);
            BackgroundLoop.Attach(this);
        }

        public void Stop()
        {
            BackgroundLoop.Detach(this);
            m_Scheduler.Stop();
        }

        /// <summary>One frame (the player loop, or a test).</summary>
        internal void Step() => m_Scheduler.Step();

        /// <summary>An injected object that is a computation joins; it leaves when Unity destroys it.</summary>
        public void Autowired(object target)
        {
            var declared = BackgroundScheduler.IsComputation(target);
            if (!declared && !(target is IBackgroundComputation))
                return;
            if (!declared || !(target is IBackgroundComputation))
                throw new InvalidOperationException(
                    "UniSpring Background: " + target.GetType().FullName + " needs both the [Background] attribute " +
                    "and one of IBackground<,>, IBackgroundEach<,,>, IBackgroundJob.");
            if (m_Scheduler.Has(target))
                return;
            m_Scheduler.Add(target);
        }

        public IDisposable Add(object computation) => m_Scheduler.Add(computation);

        public void Once(JobHandle jobs, Action done, Action cleanup) => m_Scheduler.Once(jobs, done, cleanup);

        public void Discard(object computation) => m_Scheduler.Discard(computation);

        public void Request(object computation) => m_Scheduler.Request(computation);

        public double SinceApplied(object computation) => m_Scheduler.SinceApplied(computation);

        public bool IsCancelled(object computation) => m_Scheduler.IsCancelled(computation);

        public int Slots => m_Scheduler.Slots;

        public void For(int count, int chunk, Action<int, int> body) => m_Scheduler.For(count, chunk, body);

        public BackgroundSettings Current => m_Scheduler.Current;

        public void Apply(BackgroundSettings settings) => m_Scheduler.Apply(settings);

        public int Count => m_Scheduler.Count;

        public BackgroundStat Get(int index) => m_Scheduler.Get(index);

        public bool TryGet(string name, out BackgroundStat stat) => m_Scheduler.TryGet(name, out stat);

        public BackgroundPoolStat Pool => ((IBackgroundStats)m_Scheduler).Pool;

        /// <summary>The engine as the scheduler needs it.</summary>
        private sealed class UnityHost : IBackgroundHost
        {
            public double Now => Time.realtimeSinceStartupAsDouble;

            public bool Threads => Application.platform != RuntimePlatform.WebGLPlayer;

            public bool IsAlive(object target)
            {
                var unity = target as UnityEngine.Object;
                // Not a Unity object: alive while it is added. A destroyed one compares equal to null.
                return ReferenceEquals(unity, null) || unity != null;
            }

            public bool IsActive(object target)
            {
                var behaviour = target as Behaviour;
                return ReferenceEquals(behaviour, null) || behaviour.isActiveAndEnabled;
            }

            public void FlushJobs() => JobHandle.ScheduleBatchedJobs();

            public void SetJobWorkers(int count)
                => JobsUtility.JobWorkerCount = Math.Max(0, Math.Min(count, JobsUtility.JobWorkerMaximumCount));
        }
    }
}
