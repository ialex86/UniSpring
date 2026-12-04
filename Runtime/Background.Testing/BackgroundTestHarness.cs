using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UniSpring.Background.Internal;

namespace UniSpring.Background.Testing
{
    /// <summary>
    /// The background computations without a container and without the player loop, for unit tests: add the
    /// computations under test, hand <see cref="Rounds"/>, <see cref="Parallel"/> and the rest to what needs them,
    /// and <see cref="Pump"/> a frame at a time. It runs inline unless told otherwise: gather, compute and apply
    /// happen in one pump, on the test's thread. <see cref="Delay"/> and <see cref="Hold"/> show the code under
    /// test a pool that is late, or one that never answers. The clock is the test's (<see cref="Now"/>).
    /// </summary>
    public sealed class BackgroundTestHarness : IDisposable
    {
        private readonly Host m_Host = new Host();
        private readonly BackgroundShared m_Shared = new BackgroundShared();
        private readonly BackgroundScheduler m_Scheduler;

        public BackgroundTestHarness() : this(null)
        {
        }

        /// <param name="settings">Null: the defaults, inline.</param>
        public BackgroundTestHarness(BackgroundSettings settings)
        {
            m_Scheduler = new BackgroundScheduler(
                m_Shared, settings ?? new BackgroundSettings { mode = BackgroundSettings.ModeInline }, m_Host);
        }

        public IBackgroundRegistry Registry => m_Scheduler;

        public IBackgroundRounds Rounds => m_Scheduler;

        public IBackgroundParallel Parallel => m_Scheduler;

        public IBackgroundSettings Settings => m_Scheduler;

        public IBackgroundStats Stats => m_Scheduler;

        public IBackgroundQueue Queue => new BackgroundQueue(m_Shared);

        public IMainThreadDispatcher MainThread => new MainThreadDispatcher(m_Shared);

        /// <summary>The clock the scheduler sees, real seconds.</summary>
        public double Now
        {
            get => m_Host.Time;
            set => m_Host.Time = value;
        }

        /// <summary>A round is applied this many pumps after the one that started it (0: in the same pump when inline).</summary>
        public int Delay
        {
            get => m_Scheduler.Delay;
            set => m_Scheduler.Delay = Math.Max(0, value);
        }

        /// <summary>No round in flight ever ends: the workers never answer.</summary>
        public bool Hold
        {
            get => m_Scheduler.Hold;
            set => m_Scheduler.Hold = value;
        }

        /// <summary>Unity job workers asked for by the settings last (-1: never asked).</summary>
        public int JobWorkers => m_Host.JobWorkers;

        public IDisposable Add(object computation) => m_Scheduler.Add(computation);

        /// <summary>One frame.</summary>
        public void Pump()
        {
            if (m_Scheduler.IsStopped)
                BackgroundLoop.PumpRetired();
            else
                m_Scheduler.Step();
        }

        /// <summary><paramref name="frames"/> frames, the clock moved on by <paramref name="secondsEach"/> before each.</summary>
        public void Pump(int frames, double secondsEach = 0.0)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                m_Host.Time += secondsEach;
                Pump();
            }
        }

        /// <summary>
        /// Pumps (a millisecond apart) until <paramref name="done"/> is true; false when
        /// <paramref name="timeoutMs"/> ran out. For tests on the real pool.
        /// </summary>
        public bool PumpUntil(Func<bool> done, int timeoutMs = 5000)
        {
            if (done == null)
                throw new ArgumentNullException(nameof(done));
            var watch = Stopwatch.StartNew();
            while (true)
            {
                Pump();
                if (done())
                    return true;
                if (watch.ElapsedMilliseconds >= timeoutMs)
                    return false;
                Thread.Sleep(1);
            }
        }

        /// <summary>The object counts as destroyed (as a Unity object Unity destroyed): its computation leaves at the next pump.</summary>
        public void Destroy(object target) => m_Host.Dead.Add(target);

        /// <summary>The object counts as a disabled component: no round of it starts.</summary>
        public void SetActive(object target, bool active)
        {
            if (active)
                m_Host.Inactive.Remove(target);
            else
                m_Host.Inactive.Add(target);
        }

        public void Dispose() => m_Scheduler.Stop();

        private sealed class Host : IBackgroundHost
        {
            public readonly HashSet<object> Dead = new HashSet<object>(Identity.Instance);
            public readonly HashSet<object> Inactive = new HashSet<object>(Identity.Instance);
            public double Time;
            public int JobWorkers = -1;

            public double Now => Time;

            public bool Threads => true;

            public bool IsAlive(object target) => !Dead.Contains(target);

            public bool IsActive(object target) => !Inactive.Contains(target);

            public void FlushJobs() => Unity.Jobs.JobHandle.ScheduleBatchedJobs();

            public void SetJobWorkers(int count) => JobWorkers = count;
        }

        private sealed class Identity : IEqualityComparer<object>
        {
            public static readonly Identity Instance = new Identity();

            bool IEqualityComparer<object>.Equals(object left, object right) => ReferenceEquals(left, right);

            int IEqualityComparer<object>.GetHashCode(object value)
                => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }
    }
}
