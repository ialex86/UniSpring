using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using Unity.Collections;
using Unity.Jobs;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace UniSpring.Background.Tests
{
    [TestFixture]
    public sealed class PlayModeLifecycleTests
    {
        private static volatile bool s_FinishJobs;
        private static readonly List<SceneJob> s_Jobs = new List<SceneJob>();

        private struct WaitingJob : IJob
        {
            public NativeArray<int> Data;
            public void Execute()
            {
                while (!s_FinishJobs)
                    Thread.Sleep(1);
                Data[0] = 7;
            }
        }

        [Background]
        public sealed class SceneJob : AutowiredMonoBehaviour, IBackgroundJob, IBackgroundReleased
        {
            public NativeArray<int> Data;
            public JobHandle Handle;
            public int Released;
            public int Applies;
            public bool Gather() => !Data.IsCreated;
            public JobHandle Schedule()
            {
                Data = new NativeArray<int>(1, Allocator.Persistent);
                Handle = new WaitingJob { Data = Data }.Schedule();
                return Handle;
            }
            public void Apply() => Applies++;
            public void OnReleased()
            {
                if (Data.IsCreated)
                    Data.Dispose();
                Released++;
            }
        }

        private static int RunnerCount()
        {
            var field = typeof(BackgroundLoop).GetField("s_Runners", BindingFlags.Static | BindingFlags.NonPublic);
            return ((Array)field.GetValue(null)).Length;
        }

        private static int LoopEntries()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var count = 0;
            foreach (var phase in loop.subSystemList)
                if (phase.type == typeof(UnityEngine.PlayerLoop.Update) && phase.subSystemList != null)
                    foreach (var entry in phase.subSystemList)
                        if (entry.type == BackgroundLoop.Marker)
                            count++;
            return count;
        }

        [UnityTest]
        public IEnumerator Three_Real_Play_Sessions_Without_Domain_Reload_Release_Scene_Jobs()
        {
            var enabled = EditorSettings.enterPlayModeOptionsEnabled;
            var options = EditorSettings.enterPlayModeOptions;
            s_FinishJobs = false;
            s_Jobs.Clear();
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                RuntimeContext.Configure(context => context.RegisterInstance(new BackgroundSettings
                {
                    mode = BackgroundSettings.ModeBackground, shutdownTimeoutSeconds = 0f
                }));

                for (var cycle = 0; cycle < 3; cycle++)
                {
                    s_FinishJobs = false;
                    yield return new EnterPlayMode(false);
                    Assert.IsTrue(EditorApplication.isPlaying);
                    var context = RuntimeContext.Current;
                    Assert.AreEqual(1, LoopEntries(), "one PlayerLoop callback, cycle " + cycle);
                    Assert.AreEqual(1, RunnerCount());
                    var pool = context.Get<BackgroundRunner>().Scheduler.Pool;

                    var scene = SceneManager.CreateScene("Background lifecycle " + cycle);
                    var gameObject = new GameObject("Scene computation " + cycle);
                    SceneManager.MoveGameObjectToScene(gameObject, scene);
                    var job = gameObject.AddComponent<SceneJob>();
                    s_Jobs.Add(job);
                    yield return null; // Gather and schedule in the actual Update player loop.
                    Assert.IsTrue(job.Data.IsCreated);
                    var unloading = SceneManager.UnloadSceneAsync(scene);
                    while (!unloading.isDone)
                        yield return null;
                    yield return null; // The scheduler observes Unity's destroyed component.
                    Assert.AreEqual(0, job.Applies);
                    Assert.AreEqual(0, job.Released, "job still owns its NativeArray");

                    if (cycle == 0)
                    {
                        yield return new ExitPlayMode(); // Late job lives across the next session's SubsystemRegistration.
                        Assert.AreEqual(0, RunnerCount(), "no static reference to a stopped runner");
                        Assert.IsFalse(RuntimeContext.IsBuilt);
                        s_FinishJobs = true;
                        job.Handle.Complete();
                    }
                    else
                    {
                        s_FinishJobs = true;
                        job.Handle.Complete();
                        for (var frame = 0; frame < 10 && job.Released == 0; frame++)
                            yield return null;
                        Assert.AreEqual(1, job.Released);
                        yield return new ExitPlayMode();
                        Assert.AreEqual(0, RunnerCount());
                        Assert.IsFalse(RuntimeContext.IsBuilt);
                    }

                    for (var wait = 0; wait < 100 && pool.Threads != 0; wait++)
                        yield return null;
                    Assert.AreEqual(0, pool.Threads, "old workers stopped, cycle " + cycle);
                    if (cycle == 1)
                    {
                        Assert.AreEqual(1, s_Jobs[0].Released, "late first job released in the new player loop");
                        Assert.IsFalse(s_Jobs[0].Data.IsCreated);
                    }
                }
                foreach (var job in s_Jobs)
                    Assert.AreEqual(1, job.Released, "one OnReleased per scene component");
                var retirement = typeof(BackgroundLoop).GetField("s_Retiring", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.AreEqual(0, ((System.Collections.ICollection)retirement.GetValue(null)).Count,
                    "no static reference remains to a finished old job");
            }
            finally
            {
                s_FinishJobs = true;
                foreach (var job in s_Jobs)
                {
                    if (job.Data.IsCreated)
                    {
                        job.Handle.Complete();
                        job.Data.Dispose();
                    }
                }
                s_Jobs.Clear();
                if (EditorApplication.isPlaying)
                    EditorApplication.isPlaying = false;
                RuntimeContext.ClearConfiguration();
                EditorSettings.enterPlayModeOptions = options;
                EditorSettings.enterPlayModeOptionsEnabled = enabled;
            }
        }
    }
}
