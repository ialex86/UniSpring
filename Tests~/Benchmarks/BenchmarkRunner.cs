using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using UniSpring.Background;
using UniSpring.Background.Testing;
using UniSpring.DependencyInjection;
using Unity.Profiling;
using UnityEditor;
using Unity.Jobs;
using UnityEngine;

namespace UniSpringBench
{
    /// <summary>Identical editor-host workload on v0.6.0 and the working tree. Not a functional test.</summary>
    public static class BenchmarkRunner
    {
        private sealed class Input { public long Started; }
        private sealed class Output { public long Started; }
        private sealed class Results
        {
            public int Count;
            // Capacity is fixed before measurement, so list growth is not misreported as scheduler GC.
            public readonly List<double> LatencyMs = new List<double>(750000);
        }

        [Background]
        private sealed class Computation : IBackground<Input, Output>
        {
            private readonly Results m_Results;
            private readonly int m_Spin;
            public Computation(Results results, int spin) { m_Results = results; m_Spin = spin; }
            public bool Gather(Input input) { input.Started = Stopwatch.GetTimestamp(); return true; }
            public void Compute(Input input, Output output)
            {
                var sum = 0;
                for (var index = 0; index < m_Spin; index++) sum += index;
                output.Started = input.Started + sum - sum;
            }
            public void Apply(Output output)
            {
                m_Results.Count++;
                m_Results.LatencyMs.Add((Stopwatch.GetTimestamp() - output.Started) * 1000.0 / Stopwatch.Frequency);
            }
        }

        [Background]
        private sealed class Idle : IBackground<Input, Output>
        {
            public bool Gather(Input input) => false;
            public void Compute(Input input, Output output) { }
            public void Apply(Output output) { }
        }

        private struct EmptyJob : IJob { public void Execute() { } }
        [Background]
        private sealed class Jobs : IBackgroundJob
        {
            public int Applies;
            public bool Gather() => true;
            public JobHandle Schedule() => new EmptyJob().Schedule();
            public void Apply() => Applies++;
        }

        public sealed class AsyncValue { public int Value; }
        public interface IAsyncBench { Pending<AsyncValue> Get(int value); }
        [Service]
        public sealed class AsyncBench : IAsyncBench
        {
            [Async]
            public Pending<AsyncValue> Get(int value) => Pending.Of(new AsyncValue { Value = value });
        }

        [Serializable]
        private sealed class Measurement
        {
            public string scenario;
            public int workers;
            public int operations;
            public double elapsedMs;
            public double gcBytes;
            public long mainThreadBytes;
            public long allThreadBytes;
            public int mainAllocEvents;
            public int allAllocEvents;
            public bool allocEventsExact;
            public double p50Ms;
            public double p95Ms;
        }

        [Serializable]
        private sealed class Report
        {
            public string unity = Application.unityVersion;
            public string packagePath = Environment.GetEnvironmentVariable("UNISPRING_BENCH_PACKAGE");
            public bool gcCounterSupported;
            public bool profilerCounterSupported;
            public string backend = "Editor Mono";
            public List<Measurement> measurements = new List<Measurement>();
        }

        private static bool s_GcCounterSupported;
        private static readonly string s_Only = Environment.GetEnvironmentVariable("UNISPRING_BENCH_ONLY");

        // Localization aid: UNISPRING_BENCH_ONLY=async_delivery runs one group. Empty runs everything.
        private static bool Only(string scenario)
            => string.IsNullOrEmpty(s_Only) || scenario.Contains(s_Only);

        // The pool series is noisy at 40 000 rounds; raise it to 200 000 for a longer follow-up.
        private static readonly int s_PoolRounds = Positive("UNISPRING_BENCH_POOL_ROUNDS", 40000);

        private static int Positive(string name, int fallback)
        {
            int value;
            return int.TryParse(Environment.GetEnvironmentVariable(name), out value) && value > 0
                ? value
                : fallback;
        }

        private static Measurement Measure(string scenario, int workers, int operations, Action body)
        {
            // The recorders are constructed before timing; CurrentValue is a cumulative frame counter in this
            // synchronous batch-mode editor call. The control allocation in Run verifies it actually counts.
            var mainOptions = ProfilerRecorderOptions.StartImmediately |
                              ProfilerRecorderOptions.CollectOnlyOnCurrentThread;
            using (var main = new ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame", 1, mainOptions))
            using (var all = new ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame", 1,
                       ProfilerRecorderOptions.StartImmediately | ProfilerRecorderOptions.SumAllSamplesInFrame))
            using (var mainEvents = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 65536,
                       mainOptions | ProfilerRecorderOptions.WrapAroundWhenCapacityReached))
            {
                var gc = GC.GetAllocatedBytesForCurrentThread();
                var mainBefore = main.CurrentValue;
                var allBefore = all.CurrentValue;
                var watch = Stopwatch.StartNew();
                body();
                watch.Stop();
                var measurement = new Measurement { scenario = scenario, workers = workers, operations = operations,
                    elapsedMs = watch.Elapsed.TotalMilliseconds,
                    gcBytes = s_GcCounterSupported ? GC.GetAllocatedBytesForCurrentThread() - gc : -1.0,
                    mainThreadBytes = main.CurrentValue - mainBefore,
                    allThreadBytes = all.CurrentValue - allBefore,
                    mainAllocEvents = mainEvents.Count,
                    // SumAllSamplesInFrame does not expose individual events until a real Unity frame ends.
                    allAllocEvents = -1,
                    allocEventsExact = !mainEvents.WrappedAround };
                return measurement;
            }
        }

        private static double Percentile(List<double> samples, double share)
        {
            samples.Sort();
            return samples.Count == 0 ? 0 : samples[(int)Math.Min(samples.Count - 1, share * samples.Count)];
        }

        public static void Run()
        {
            var report = new Report();
            var beforeProbe = GC.GetAllocatedBytesForCurrentThread();
            var probe = new byte[16384];
            GC.KeepAlive(probe);
            s_GcCounterSupported = GC.GetAllocatedBytesForCurrentThread() > beforeProbe;
            report.gcCounterSupported = s_GcCounterSupported;
            using (var check = new ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame", 1,
                       ProfilerRecorderOptions.StartImmediately | ProfilerRecorderOptions.CollectOnlyOnCurrentThread))
            {
                var before = check.CurrentValue;
                var control = new byte[16384];
                GC.KeepAlive(control);
                report.profilerCounterSupported = check.Valid && check.CurrentValue - before >= 16384;
            }
            if (!report.profilerCounterSupported)
                throw new InvalidOperationException("GC Allocated In Frame failed the 16 KiB control allocation");
            report.measurements.Add(Measure("measurement_control", 0, 0, () => { }));
            if (Only("empty_scheduler"))
            using (var empty = new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeInline }))
            {
                empty.Pump(1000);
                report.measurements.Add(Measure("empty_scheduler", 0, 150000, () => empty.Pump(150000)));
            }
            if (Only("idle_128"))
            using (var idle = new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeInline }))
            {
                for (var index = 0; index < 128; index++) idle.Add(new Idle());
                idle.Pump(100);
                report.measurements.Add(Measure("idle_128_entries", 0, 20000, () => idle.Pump(20000)));
            }
            if (Only("inline_128"))
            using (var inline = new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeInline }))
            {
                var results = new Results();
                for (var index = 0; index < 128; index++) inline.Add(new Computation(results, 100));
                inline.Pump(100);
                var frames = new List<double>(5000);
                var measurement = Measure("inline_128_frame", 0, 5000, () =>
                {
                    for (var index = 0; index < 5000; index++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        inline.Pump();
                        frames.Add((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
                    }
                });
                measurement.p50Ms = Percentile(frames, 0.50);
                measurement.p95Ms = Percentile(frames, 0.95);
                report.measurements.Add(measurement);
            }
            if (Only("pool_"))
            foreach (var workers in new[] { 1, 2, 4, 0 })
            {
                using (var pool = new BackgroundTestHarness(new BackgroundSettings
                {
                    mode = BackgroundSettings.ModeBackground, workers = workers
                }))
                {
                    var results = new Results();
                    for (var index = 0; index < 32; index++) pool.Add(new Computation(results, 2000));
                    pool.Pump(1000);
                    var rounds = s_PoolRounds;
                    var target = results.Count + rounds;
                    var measurement = Measure("pool_" + rounds + "_rounds", workers, rounds, () =>
                    {
                        var deadline = Stopwatch.StartNew();
                        while (results.Count < target && deadline.ElapsedMilliseconds < 120000)
                            pool.Pump();
                        if (results.Count < target) throw new Exception("pool benchmark timed out at " + results.Count);
                    });
                    measurement.p50Ms = Percentile(results.LatencyMs, 0.50);
                    measurement.p95Ms = Percentile(results.LatencyMs, 0.95);
                    report.measurements.Add(measurement);
                }
            }
            if (Only("unity_jobs"))
            using (var jobs = new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeBackground }))
            {
                var job = new Jobs();
                jobs.Add(job);
                jobs.Pump(100);
                var target = job.Applies + 5000;
                report.measurements.Add(Measure("unity_jobs_5000", 0, 5000, () =>
                {
                    var deadline = Stopwatch.StartNew();
                    while (job.Applies < target && deadline.ElapsedMilliseconds < 30000)
                        jobs.Pump();
                    if (job.Applies < target) throw new Exception("Unity Job benchmark timed out");
                }));
            }
            if (Only("one_off"))
            using (var maintenance = new BackgroundTestHarness())
            {
                var done = 0;
                void EnqueueOnce(int count)
                {
                    for (var index = 0; index < count; index++)
                        maintenance.Registry.Once(default(JobHandle), () => done++);
                }
                EnqueueOnce(1000);
                maintenance.Pump();
                done = 0;
                EnqueueOnce(1000);
                report.measurements.Add(Measure("one_off_1000", 0, 1000, () =>
                {
                    maintenance.Pump();
                    if (done != 1000) throw new Exception("maintenance did not finish");
                }));
            }
            if (Only("async_delivery"))
            using (var delivery = new BackgroundTestHarness())
            {
                var shared = typeof(BackgroundTestHarness).GetField("m_Shared", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(delivery);
                var type = typeof(Pending<object>);
                var constructor = type.GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { shared.GetType() }, null);
                var complete = type.GetMethod("Complete", BindingFlags.NonPublic | BindingFlags.Instance);
                var done = 0;
                void Enqueue(int count)
                {
                    for (var index = 0; index < count; index++)
                    {
                        var result = (Pending<object>)constructor.Invoke(new[] { shared });
                        result.Then(_ => done++);
                        complete.Invoke(result, new object[] { new object() });
                    }
                }
                // Warm the generic delivery path and the scheduler step; the measured set is a fresh one.
                Enqueue(1000);
                delivery.Pump();
                done = 0;
                Enqueue(1000);
                report.measurements.Add(Measure("async_delivery_1000", 0, 1000, () =>
                {
                    delivery.Pump();
                    if (done != 1000) throw new Exception("delivery did not finish");
                }));
            }
            if (Only("retirement"))
            using (var retirement = new BackgroundTestHarness())
            {
                var tokens = new IDisposable[1000];
                void AddBatch()
                {
                    for (var index = 0; index < tokens.Length; index++) tokens[index] = retirement.Add(new Idle());
                }
                AddBatch();
                for (var index = 0; index < tokens.Length; index++) tokens[index].Dispose();
                retirement.Pump();
                AddBatch();
                report.measurements.Add(Measure("retirement_shutdown_1000", 0, 1000, () =>
                {
                    for (var index = 0; index < tokens.Length; index++) tokens[index].Dispose();
                    retirement.Pump();
                    retirement.Dispose();
                }));
            }
            // Public, actually advised interface call, not a reflected Pending constructor. Admission includes
            // creating the Pending and the body's tiny result; delivery is measured in its own Step.
            if (Only("async_admission"))
            using (var context = ApplicationContext.Build(new[]
                   { typeof(AsyncBench).Assembly, typeof(BackgroundSettings).Assembly },
                   new ContextOptions { Configure = root => root.RegisterInstance(new BackgroundSettings
                   { mode = BackgroundSettings.ModeInline }) }))
            {
                var service = context.Get<IAsyncBench>();
                var pending = new Pending<AsyncValue>[1000];
                for (var index = 0; index < 100; index++) service.Get(index);
                context.Get<IBackgroundSettings>();
                report.measurements.Add(Measure("async_admission_1000", 0, 1000, () =>
                {
                    for (var index = 0; index < pending.Length; index++) pending[index] = service.Get(index);
                }));
                GC.KeepAlive(pending);
            }
            if (Only("keyed_subscriptions"))
            using (var subscriptions = new KeyedSubscriptions<int, int>())
            using (var scope = new SubscriptionScope())
            {
                var delivered = 0;
                for (var listener = 0; listener < 8; listener++) scope.Add(subscriptions.Subscribe(1, _ => delivered++));
                subscriptions.Publish(1, 0);
                report.measurements.Add(Measure("keyed_subscriptions_publish_100000", 0, 100000, () =>
                {
                    for (var index = 0; index < 100000; index++) subscriptions.Publish(1, index);
                }));
                if (delivered != 800008) throw new InvalidOperationException("Subscription benchmark lost a delivery.");
            }
            var json = JsonUtility.ToJson(report, true);
            File.WriteAllText(Environment.GetEnvironmentVariable("UNISPRING_BENCH_OUTPUT"), json);
            UnityEngine.Debug.Log("UNISPRING_BENCH " + json);
        }
    }
}
