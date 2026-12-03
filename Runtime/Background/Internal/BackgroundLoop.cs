using System;
using System.Collections.Generic;
using System.Threading;
using UniSpring.Logging;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.LowLevel;

namespace UniSpring.Background.Internal
{
    /// <summary>
    /// The scheduler's entry in Unity's player loop: the first system of the Update phase, so the results of the
    /// last rounds are in place before any script's Update reads them and the new rounds run on the pool while the
    /// main thread does the rest of the frame. Installed while the game plays; an editor without domain reload
    /// keeps the loop between sessions, so the entry is replaced, never added twice.
    /// </summary>
    internal static class BackgroundLoop
    {
        private struct UniSpringBackground
        {
        }

        private static BackgroundRunner[] s_Runners = new BackgroundRunner[0];
        private static readonly object s_Gate = new object();
        // Holds only unfinished work and its pool, never the scheduler directly. A user computation can itself
        // reference the former container; it must remain alive until its native/managed work really finishes.
        private static readonly Queue<Retirement> s_Retiring = new Queue<Retirement>();
        private static int s_RetiredCount;

        /// <summary>Cheap gate for the per-frame step: no retired work needs pumping.</summary>
        internal static bool HasRetired => Volatile.Read(ref s_RetiredCount) != 0;

        private struct Retirement
        {
            public Entry Entry;
            public WorkerPool Pool;
            public JobHandle Jobs;
            public bool Once;
            public Action Cleanup;
        }

        internal static void RetireLater(Entry entry, WorkerPool pool)
        {
            lock (s_Gate)
            {
                s_Retiring.Enqueue(new Retirement { Entry = entry, Pool = pool });
                s_RetiredCount = s_Retiring.Count;
            }
        }

        internal static void RetireLater(JobHandle jobs, Action cleanup)
        {
            lock (s_Gate)
            {
                s_Retiring.Enqueue(new Retirement { Jobs = jobs, Once = true, Cleanup = cleanup });
                s_RetiredCount = s_Retiring.Count;
            }
        }

        /// <summary>Nonblocking completion, even with no running container (also usable by the test harness).</summary>
        internal static void PumpRetired()
        {
            if (!HasRetired)
                return;
            Retirement work;
            lock (s_Gate)
            {
                if (s_Retiring.Count == 0)
                    return;
                work = s_Retiring.Dequeue();
                s_RetiredCount = s_Retiring.Count;
            }
            try
            {
                if (work.Once)
                {
                    if (!work.Jobs.IsCompleted)
                    {
                        RetireAgain(work);
                        return;
                    }
                    work.Jobs.Complete();
                }
                else if (work.Entry.InCallback || !work.Entry.Poll(work.Pool) ||
                         !work.Entry.CompleteReady(work.Pool))
                {
                    RetireAgain(work);
                    return;
                }
            }
            catch (Exception exception)
            {
                RetireAgain(work);
                GameLog.Error("Background: finishing retired work failed; resources are retained.", exception);
                return;
            }
            if (work.Once)
            {
                try { work.Cleanup?.Invoke(); }
                catch (Exception exception) { GameLog.Error("Background: one-off shutdown cleanup failed.", exception); }
                return;
            }
            work.Entry.InFlight = false;
            try { work.Entry.Release(); }
            catch (Exception exception) { GameLog.Error("Background: releasing retired computation failed.", exception); }
        }

        private static void RetireAgain(Retirement work)
        {
            lock (s_Gate)
            {
                s_Retiring.Enqueue(work);
                s_RetiredCount = s_Retiring.Count;
            }
        }

        /// <summary>The type of the entry.</summary>
        internal static readonly Type Marker = typeof(UniSpringBackground);

        public static void Attach(BackgroundRunner runner)
        {
            lock (s_Gate)
                s_Runners = new List<BackgroundRunner>(s_Runners) { runner }.ToArray();
            if (Application.isPlaying)
                Install();
        }

        public static void Detach(BackgroundRunner runner)
        {
            lock (s_Gate)
            {
                var runners = new List<BackgroundRunner>(s_Runners);
                runners.Remove(runner);
                s_Runners = runners.ToArray();
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            lock (s_Gate)
                s_Runners = new BackgroundRunner[0];
        }

        private static void Install()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (loop.subSystemList == null)
                return;
            PlayerLoop.SetPlayerLoop(WithEntry(loop, Step));
        }

        /// <summary>The loop with the entry first in the Update phase; an entry already there is replaced.</summary>
        internal static PlayerLoopSystem WithEntry(PlayerLoopSystem loop, PlayerLoopSystem.UpdateFunction step)
        {
            if (loop.subSystemList == null)
                return loop;
            var systems = (PlayerLoopSystem[])loop.subSystemList.Clone();
            for (var index = 0; index < systems.Length; index++)
            {
                if (systems[index].type != typeof(UnityEngine.PlayerLoop.Update))
                    continue;
                var entries = new List<PlayerLoopSystem>
                {
                    new PlayerLoopSystem { type = Marker, updateDelegate = step }
                };
                if (systems[index].subSystemList != null)
                {
                    foreach (var entry in systems[index].subSystemList)
                    {
                        if (entry.type != Marker)
                            entries.Add(entry);
                    }
                }

                systems[index].subSystemList = entries.ToArray();
            }

            loop.subSystemList = systems;
            return loop;
        }

        private static void Step()
        {
            var runners = s_Runners;
            if (runners.Length == 0)
                PumpRetired();
            for (var index = 0; index < runners.Length; index++)
            {
                try
                {
                    runners[index].Step();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }
}
