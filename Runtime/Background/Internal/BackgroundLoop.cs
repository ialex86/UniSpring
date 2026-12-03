using System;
using System.Collections.Generic;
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
