using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using Unity.Jobs;

namespace UniSpring.Background.Tests
{
    [TestFixture]
    public sealed class StressTests
    {
        public sealed class Value { public int Number; }
        public interface ICalls { Pending<Value> Call(int number); }

        public sealed class Calls : ICalls
        {
            [Async]
            public Pending<Value> Call(int number) => Pending.Of(new Value { Number = number });
        }

        [Background]
        private sealed class Work : IBackground<NumberInput, NumberOutput>, IBackgroundReleased
        {
            public int Fault;
            public int Released;
            public int Registrations;
            public bool Gather(NumberInput input)
            {
                if (Fault == 1) throw new InvalidOperationException("gather");
                input.Value = 1;
                return true;
            }
            public void Compute(NumberInput input, NumberOutput output)
            {
                if (Fault == 2) throw new InvalidOperationException("compute");
                output.Value = input.Value;
            }
            public void Apply(NumberOutput output)
            {
                if (Fault == 3) throw new InvalidOperationException("apply");
            }
            public void OnReleased() => Interlocked.Increment(ref Released);
        }

        private struct TinyJob : IJob { public void Execute() { } }

        private sealed class Host : IBackgroundHost
        {
            private readonly Stopwatch m_Watch = Stopwatch.StartNew();
            public double Now => m_Watch.Elapsed.TotalSeconds;
            public bool Threads => true;
            public bool IsAlive(object target) => true;
            public bool IsActive(object target) => true;
            public void FlushJobs() => JobHandle.ScheduleBatchedJobs();
            public void SetJobWorkers(int count) { }
        }

        // Fixed seeds reproduce CI failures; a caller may set UNISPRING_STRESS_SEED for another recorded run.
        [TestCase(1, 1337)]
        [TestCase(2, 42137)]
        [TestCase(4, 99017)]
        public void One_Hundred_Twenty_Thousand_Mixed_Operations_Have_No_Lost_Results(int workers, int seed)
        {
            var overrideSeed = Environment.GetEnvironmentVariable("UNISPRING_STRESS_SEED");
            int selected;
            if (int.TryParse(overrideSeed, out selected)) seed = selected;
            TestContext.WriteLine("Background stress: workers=" + workers + ", seed=" + seed + ", operations=120000");
            var random = new Random(seed);
            var remaining = 120000;
            var epochs = 0;
            var reused = 0;
            var interrupted = 0;
            using (var log = new CaptureLog())
            {
                while (remaining > 0)
                {
                    var length = Math.Min(remaining, random.Next(1000, 8001));
                    remaining -= length;
                    // Alternate draining and abrupt shutdown; the final epoch always drains.
                    var drain = remaining == 0 || epochs % 2 == 0;
                    if (!drain) interrupted++;
                    reused += RunEpoch(random, workers, length, drain);
                    epochs++;
                }
            }
            Assert.Greater(interrupted, 0);
            Assert.Greater(reused, 0);
            TestContext.WriteLine("epochs=" + epochs + ", interrupted=" + interrupted + ", reused=" + reused);
        }

        private sealed class Registration
        {
            public Work Target;
            public IDisposable Handle;
        }

        private sealed class ResultProbe
        {
            public Pending<Value> Result;
            public int Expected;
            public bool Discarded;
            public int Deliveries;
            public bool WrongValue;
            public void Deliver(Value value)
            {
                Deliveries++;
                WrongValue |= value == null || value.Number != Expected;
            }
        }

        private sealed class JobProbe
        {
            public int Done;
            public int Cleanup;
            public void OnDone() => Done++;
            public void OnCleanup() => Cleanup++;
        }

        private static int RunEpoch(Random random, int workers, int length, bool drain)
        {
            var shared = new BackgroundShared();
            var scheduler = new BackgroundScheduler(shared, new BackgroundSettings
            {
                workers = workers, mode = BackgroundSettings.ModeBackground, shutdownTimeoutSeconds = 0.2f
            }, new Host());
            var calls = AopProxies.Create<ICalls>(new Calls(), new AsyncInterceptor(shared));
            var active = new List<Registration>();
            var all = new List<Work>();
            var reusable = new List<Work>();
            var pending = new List<ResultProbe>();
            var jobs = new List<JobProbe>();
            var reused = 0;
            try
            {
                for (var operation = 0; operation < length; operation++)
                {
                    var action = random.Next(100);
                    if (action < 16 && active.Count < 32)
                    {
                        var target = new Work { Fault = random.Next(60) == 0 ? random.Next(1, 4) : 0 };
                        all.Add(target);
                        active.Add(new Registration { Target = target, Handle = scheduler.Add(target) });
                        target.Registrations++;
                    }
                    else if (action < 25 && active.Count < 32 && reusable.Count > 0)
                    {
                        var index = random.Next(reusable.Count);
                        var target = reusable[index];
                        if (target.Released != target.Registrations)
                        {
                            Assert.Throws<InvalidOperationException>(() => scheduler.Add(target), "a retiring target cannot be reused");
                        }
                        else
                        {
                            active.Add(new Registration { Target = target, Handle = scheduler.Add(target) });
                            target.Registrations++;
                            reusable.RemoveAt(index);
                            reused++;
                        }
                    }
                    else if (action < 42 && active.Count > 0)
                    {
                        var index = random.Next(active.Count);
                        var registration = active[index];
                        registration.Handle.Dispose();
                        reusable.Add(registration.Target);
                        active.RemoveAt(index);
                    }
                    else if (action < 72)
                    {
                        var probe = new ResultProbe { Result = calls.Call(operation), Expected = operation };
                        pending.Add(probe);
                        if (random.Next(3) == 0)
                        {
                            probe.Discarded = true;
                            probe.Result.Discard();
                        }
                        else
                            probe.Result.Then(probe.Deliver);
                    }
                    else if (action < 80)
                    {
                        scheduler.Apply(new BackgroundSettings
                        {
                            mode = random.Next(4) == 0 ? BackgroundSettings.ModeInline : BackgroundSettings.ModeBackground,
                            workers = random.Next(1, workers + 1),
                            normalEvery = random.Next(2, 8), lowEvery = random.Next(2, 10),
                            frameBudgetMs = random.Next(3) == 0 ? 0.02f : 0f
                        });
                    }
                    else if (action < 85)
                    {
                        var probe = new JobProbe();
                        jobs.Add(probe);
                        scheduler.Once(new TinyJob().Schedule(), probe.OnDone, probe.OnCleanup);
                    }
                    else
                        scheduler.Step();
                }

                if (drain)
                {
                    foreach (var registration in active) registration.Handle.Dispose();
                    active.Clear();
                    var timeout = Stopwatch.StartNew();
                    while (timeout.ElapsedMilliseconds < 10000 &&
                           (shared.PendingCount > 0 || shared.DeliveryCount > 0 || scheduler.Pool.Busy > 0 ||
                            !all.TrueForAll(target => target.Released == target.Registrations) ||
                            !pending.TrueForAll(probe => probe.Discarded ? probe.Result.IsDiscarded : probe.Deliveries == 1) ||
                            !jobs.TrueForAll(job => job.Done == 1)))
                    {
                        scheduler.Step();
                        Thread.Sleep(1);
                    }
                    // These assertions must run BEFORE Stop can hide a lost result by cancelling it.
                    foreach (var probe in pending)
                    {
                        if (probe.Discarded) Assert.IsTrue(probe.Result.IsDiscarded);
                        else
                        {
                            Assert.IsTrue(probe.Result.IsDone);
                            Assert.IsFalse(probe.Result.IsCancelled);
                            Assert.IsNull(probe.Result.Failure);
                            Assert.AreEqual(1, probe.Deliveries);
                        }
                        Assert.IsFalse(probe.WrongValue);
                    }
                    foreach (var job in jobs)
                    {
                        Assert.AreEqual(1, job.Done);
                        Assert.AreEqual(0, job.Cleanup);
                    }
                    foreach (var target in all) Assert.AreEqual(target.Registrations, target.Released);
                    Assert.AreEqual(0, shared.PendingCount);
                    Assert.AreEqual(0, shared.DeliveryCount);
                }

                var beforeStop = 0;
                foreach (var probe in pending) beforeStop += probe.Deliveries;
                scheduler.Stop();
                var stopped = Stopwatch.StartNew();
                while (stopped.ElapsedMilliseconds < 10000 &&
                       (scheduler.Pool.Threads != 0 ||
                        !all.TrueForAll(target => target.Released == target.Registrations) ||
                        !jobs.TrueForAll(job => job.Done + job.Cleanup == 1)))
                {
                    BackgroundLoop.PumpRetired();
                    Thread.Sleep(1);
                }
                var afterStop = 0;
                foreach (var probe in pending)
                {
                    Assert.IsTrue(probe.Result.IsDone || probe.Result.IsDiscarded, "no Pending left waiting");
                    Assert.LessOrEqual(probe.Deliveries, 1);
                    Assert.IsFalse(probe.WrongValue);
                    if (probe.Discarded) Assert.AreEqual(0, probe.Deliveries);
                    afterStop += probe.Deliveries;
                }
                foreach (var target in all)
                    Assert.AreEqual(target.Registrations, target.Released, "one release per registration");
                foreach (var job in jobs)
                    Assert.AreEqual(1, job.Done + job.Cleanup, "each accepted one-off job must complete or clean up once");
                Assert.AreEqual(0, scheduler.Pool.Threads);
                Assert.AreEqual(0, shared.PendingCount);
                Assert.AreEqual(0, shared.DeliveryCount);
                Assert.AreEqual(beforeStop, afterStop, "no callbacks after shutdown starts");
                return reused;
            }
            finally
            {
                foreach (var registration in active) registration.Handle.Dispose();
                scheduler.Stop();
                var timeout = Stopwatch.StartNew();
                while (timeout.ElapsedMilliseconds < 10000 && (scheduler.Pool.Threads > 0 || BackgroundLoop.HasRetired))
                {
                    BackgroundLoop.PumpRetired();
                    Thread.Sleep(1);
                }
            }
        }
    }
}
