using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using UniSpring.Background.Internal;
using UniSpring.Background.Testing;
using UniSpring.DependencyInjection;
using Unity.Jobs;
using UnityEngine.LowLevel;

namespace UniSpring.Background.Tests
{
    /// <summary>The pool itself: whose turn it is, and how its threads come and go.</summary>
    [TestFixture]
    public sealed class WorkerPoolTests
    {
        private sealed class Note : IPoolWork
        {
            private readonly List<string> m_Order;
            private readonly string m_Name;
            private readonly ManualResetEventSlim m_Gate;
            public int Slot = -1;

            public Note(List<string> order, string name, ManualResetEventSlim gate = null)
            {
                m_Order = order;
                m_Name = name;
                m_Gate = gate;
            }

            public int DroppedCount;

            public void Dropped() => DroppedCount++;

            public void Run(int worker)
            {
                Slot = worker;
                if (m_Gate != null)
                    m_Gate.Wait();
                lock (m_Order)
                    m_Order.Add(m_Name);
            }
        }

        private static bool Until(Func<bool> done)
        {
            for (var tries = 0; tries < 5000 && !done(); tries++)
                Thread.Sleep(1);
            return done();
        }

        [Test]
        public void Work_Is_Taken_By_Priority()
        {
            var pool = new WorkerPool(4);
            pool.Configure(1, ThreadPriority.Normal, 100);
            var order = new List<string>();
            var gate = new ManualResetEventSlim(false);
            pool.Enqueue(new Note(order, "blocker", gate), BackgroundPriority.Normal);
            Assert.IsTrue(Until(() => pool.Busy == 1));

            pool.Enqueue(new Note(order, "low"), BackgroundPriority.Low);
            pool.Enqueue(new Note(order, "normal"), BackgroundPriority.Normal);
            pool.Enqueue(new Note(order, "high"), BackgroundPriority.High);
            gate.Set();

            Assert.IsTrue(Until(() => { lock (order) return order.Count == 4; }));
            Assert.AreEqual(new[] { "blocker", "high", "normal", "low" }, order.ToArray());
            Assert.IsTrue(pool.Stop(2000));
        }

        [Test]
        public void The_Low_Queue_Gets_Its_Turn_While_Others_Wait()
        {
            var pool = new WorkerPool(4);
            pool.Configure(1, ThreadPriority.Normal, 3);
            var order = new List<string>();
            var gate = new ManualResetEventSlim(false);
            pool.Enqueue(new Note(order, "blocker", gate), BackgroundPriority.Normal);
            Assert.IsTrue(Until(() => pool.Busy == 1));

            pool.Enqueue(new Note(order, "low"), BackgroundPriority.Low);
            for (var index = 0; index < 6; index++)
                pool.Enqueue(new Note(order, "normal" + index), BackgroundPriority.Normal);
            gate.Set();

            Assert.IsTrue(Until(() => { lock (order) return order.Count == 8; }));
            Assert.Less(order.IndexOf("low"), order.IndexOf("normal5"), "low did not wait for every normal one");
            Assert.IsTrue(pool.Stop(2000));
        }

        [Test]
        public void Waiting_Copies_Are_Withdrawn_And_Slots_Stay_Below_The_Capacity()
        {
            var pool = new WorkerPool(3);
            pool.Configure(1, ThreadPriority.Normal, 8);
            var order = new List<string>();
            var gate = new ManualResetEventSlim(false);
            var blocker = new Note(order, "blocker", gate);
            pool.Enqueue(blocker, BackgroundPriority.Normal);
            Assert.IsTrue(Until(() => pool.Busy == 1));
            var waiting = new Note(order, "waiting");
            pool.Enqueue(waiting, BackgroundPriority.Normal, 3);

            Assert.AreEqual(3, pool.Withdraw(waiting));
            gate.Set();
            Assert.IsTrue(Until(() => pool.Busy == 0));

            Assert.AreEqual(new[] { "blocker" }, order.ToArray());
            Assert.That(blocker.Slot, Is.InRange(0, pool.Capacity - 1));
            Assert.AreEqual(-1, pool.CurrentSlot, "the test's thread is not a pool thread");
            Assert.IsTrue(pool.Stop(2000));
            Assert.AreEqual(0, pool.Threads);
        }

        [Test]
        public void A_Stream_Of_High_Work_Does_Not_Starve_Normal_Work()
        {
            var pool = new WorkerPool(4);
            pool.Configure(1, ThreadPriority.Normal, 100, 4);
            var order = new List<string>();
            var gate = new ManualResetEventSlim(false);
            pool.Enqueue(new Note(order, "blocker", gate), BackgroundPriority.Normal);
            Assert.IsTrue(Until(() => pool.Busy == 1));

            pool.Enqueue(new Note(order, "normal"), BackgroundPriority.Normal);
            for (var index = 0; index < 12; index++)
                pool.Enqueue(new Note(order, "high" + index), BackgroundPriority.High);
            gate.Set();

            Assert.IsTrue(Until(() => { lock (order) return order.Count == 14; }));
            Assert.Less(order.IndexOf("normal"), 5, "normal waited at most its turn: " + string.Join(",", order));
            Assert.IsTrue(pool.Stop(2000));
        }

        [Test]
        public void Stopping_Tells_Every_Copy_That_Never_Ran()
        {
            var pool = new WorkerPool(4);
            pool.Configure(1, ThreadPriority.Normal, 8);
            var order = new List<string>();
            var gate = new ManualResetEventSlim(false);
            pool.Enqueue(new Note(order, "blocker", gate), BackgroundPriority.Normal);
            Assert.IsTrue(Until(() => pool.Busy == 1));
            var waiting = new Note(order, "waiting");
            pool.Enqueue(waiting, BackgroundPriority.Low, 3);

            Assert.IsFalse(pool.Stop(50), "the blocker is still running");
            gate.Set();

            Assert.AreEqual(3, waiting.DroppedCount);
            Assert.IsFalse(pool.TryEnqueue(waiting, BackgroundPriority.Normal));
            Assert.IsTrue(Until(() => pool.Threads == 0));
            Assert.AreEqual(new[] { "blocker" }, order.ToArray());
        }

        [Test]
        public void Fewer_Workers_End_The_Surplus_Threads()
        {
            var pool = new WorkerPool(4);
            pool.Configure(3, ThreadPriority.Normal, 8);
            var order = new List<string>();
            for (var index = 0; index < 30; index++)
                pool.Enqueue(new Note(order, "n"), BackgroundPriority.Normal);
            Assert.IsTrue(Until(() => { lock (order) return order.Count == 30; }));

            pool.Configure(1, ThreadPriority.Normal, 8);

            Assert.IsTrue(Until(() => pool.Threads <= 1));
            Assert.AreEqual(1, pool.Workers);
            Assert.IsTrue(pool.Stop(2000));
        }
    }

    /// <summary>One-off work: the result on its way, the [Async] advice, jobs.</summary>
    [TestFixture]
    public sealed class AsyncAndJobTests
    {
        private CaptureLog m_Log;

        [SetUp]
        public void SetUp() => m_Log = new CaptureLog();

        [TearDown]
        public void TearDown() => m_Log.Dispose();

        internal sealed class Frame
        {
            public int Beams;
        }

        internal interface IFrames
        {
            Pending<Frame> Make(int beams);

            Frame MakeNow(int beams);
        }

        internal sealed class Frames : IFrames
        {
            public int Thread;
            public bool Fail;

            [Async(Priority = BackgroundPriority.Low)]
            public Pending<Frame> Make(int beams)
            {
                Thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                if (Fail)
                    throw new InvalidOperationException("frame");
                return Pending.Of(new Frame { Beams = beams });
            }

            [Async]
            public Frame MakeNow(int beams) => new Frame { Beams = beams };
        }

        /// <summary>The call as the container's proxy would hand it to the advice.</summary>
        private sealed class Call : IMethodInvocation
        {
            private readonly Frames m_Target;
            private readonly int m_Beams;

            public Call(Frames target, int beams)
            {
                m_Target = target;
                m_Beams = beams;
            }

            public MethodInfo Method => typeof(IFrames).GetMethod("Make");

            public MethodInfo TargetMethod => typeof(Frames).GetMethod("Make");

            public object Target => m_Target;

            public object[] Arguments => new object[] { m_Beams };

            public object Proceed() => m_Target.Make(m_Beams);
        }

        private static AsyncInterceptor Advice(BackgroundShared shared) => new AsyncInterceptor(shared);

        [Test]
        public void A_Result_That_Is_There_Calls_Then_At_Once()
        {
            Frame taken = null;
            var pending = Pending.Of(new Frame { Beams = 3 }).Then(frame => taken = frame);

            Assert.IsTrue(pending.IsDone);
            Assert.AreEqual(3, taken.Beams);
            Exception caught = null;
            Pending.Failed<Frame>(new InvalidOperationException("no")).Catch(failure => caught = failure);
            Assert.AreEqual("no", caught.Message);
            Assert.AreEqual(0, m_Log.Count("ERROR"));
        }

        [Test]
        public void The_Advice_Matches_Only_Async_Methods_That_Return_Pending()
        {
            var advice = Advice(new BackgroundShared());

            Assert.IsTrue(advice.Matches(typeof(Frames).GetMethod("Make")));
            Assert.IsFalse(advice.Matches(typeof(Frames).GetMethod("ToString")));
            Assert.Throws<NotSupportedException>(() => advice.Matches(typeof(Frames).GetMethod("MakeNow")));
        }

        [Test]
        public void An_Async_Call_Runs_On_The_Pool_And_Then_Is_Called_By_The_Step()
        {
            using (var harness = Harness.Pool())
            {
                var shared = SharedOf(harness);
                var frames = new Frames();
                Frame made = null;
                var thenThread = 0;

                var pending = (Pending<Frame>)Advice(shared).Invoke(new Call(frames, 7));
                pending.Then(frame =>
                {
                    made = frame;
                    thenThread = Thread.CurrentThread.ManagedThreadId;
                });

                Assert.IsTrue(harness.PumpUntil(() => made != null));
                Assert.AreEqual(7, made.Beams);
                Assert.AreNotEqual(Thread.CurrentThread.ManagedThreadId, frames.Thread);
                Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, thenThread);
            }
        }

        [Test]
        public void An_Async_Failure_Goes_To_Catch_And_An_Uncaught_One_Is_Logged()
        {
            using (var harness = Harness.Pool())
            {
                var shared = SharedOf(harness);
                var frames = new Frames { Fail = true };
                Exception caught = null;

                var caughtOne = (Pending<Frame>)Advice(shared).Invoke(new Call(frames, 1));
                caughtOne.Catch(failure => caught = failure);
                Assert.IsTrue(harness.PumpUntil(() => caught != null));
                Assert.AreEqual("frame", caught.Message);
                Assert.AreEqual(0, m_Log.Count("ERROR"));

                var unheard = (Pending<Frame>)Advice(shared).Invoke(new Call(frames, 1));
                Assert.IsTrue(harness.PumpUntil(() => m_Log.Count("ERROR") == 1));
                Assert.IsTrue(unheard.IsDone);
                Frame none;
                Assert.IsFalse(unheard.TryTake(out none));
            }
        }

        [Test]
        public void A_Discarded_Call_Calls_Nothing()
        {
            using (var harness = Harness.Pool())
            {
                var shared = SharedOf(harness);
                var called = false;

                var pending = (Pending<Frame>)Advice(shared).Invoke(new Call(new Frames(), 1));
                pending.Then(frame => called = true);
                pending.Discard();
                harness.Pump(20);
                Thread.Sleep(20);
                harness.Pump(20);

                pending.Then(frame => called = true).Catch(failure => called = true);
                harness.Pump(2);

                Assert.IsFalse(called);
                Assert.IsTrue(pending.IsDiscarded);
                Assert.IsFalse(pending.IsDone);
            }
        }

        [Test]
        public void An_Async_Call_The_Pool_Dropped_Or_Refused_Is_Cancelled_Not_Left_Waiting()
        {
            var settings = new BackgroundSettings
            {
                mode = BackgroundSettings.ModeBackground, workers = 1, shutdownTimeoutSeconds = 0.1f
            };
            var harness = new BackgroundTestHarness(settings);
            var shared = SharedOf(harness);
            var blocker = new Doubler { Gate = new ManualResetEventSlim(false) };
            harness.Add(blocker);
            harness.Pump();
            Assert.IsTrue(harness.PumpUntil(() => harness.Stats.Pool.Busy == 1 && blocker.Computes == 1),
                "the only worker is busy with the blocker");

            var frames = new Frames();
            var queued = (Pending<Frame>)Advice(shared).Invoke(new Call(frames, 1));
            Assert.AreEqual(1, harness.Stats.Pool.QueuedLow, "the call waits in the low queue");
            harness.Dispose();
            blocker.Gate.Set();
            var refused = (Pending<Frame>)Advice(shared).Invoke(new Call(new Frames(), 2));

            Assert.AreEqual(0, frames.Thread, "the queued call never ran");
            Assert.IsTrue(queued.IsDone, "the queued call ended");
            Assert.IsTrue(queued.IsCancelled, "the queued call was cancelled: " + queued.Failure);
            Assert.IsInstanceOf<OperationCanceledException>(queued.Failure);
            Assert.IsTrue(refused.IsCancelled, "a call after the stop does not throw: it is cancelled");
            Assert.AreEqual(0, m_Log.Count("ERROR"), "a cancellation is not an error");
        }

        [Test]
        public void Inline_An_Async_Call_Runs_Here_And_Then_Waits_For_The_Step()
        {
            using (var harness = Harness.Inline())
            {
                var shared = SharedOf(harness);
                var frames = new Frames();
                var called = false;

                var pending = (Pending<Frame>)Advice(shared).Invoke(new Call(frames, 2));
                pending.Then(frame => called = true);

                Assert.IsTrue(pending.IsDone);
                Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, frames.Thread);
                Assert.IsFalse(called);
                harness.Pump();
                Assert.IsTrue(called);
            }
        }

        [Background]
        private sealed class Culler : IBackgroundJob
        {
            public int Scheduled;
            public int Applies;

            public bool Gather() => true;

            public JobHandle Schedule()
            {
                Scheduled++;
                return default(JobHandle);
            }

            public void Apply() => Applies++;
        }

        [Test]
        public void A_Job_Computation_Is_Applied_Once_Its_Jobs_Are_Done()
        {
            using (var harness = Harness.Pool())
            {
                var culler = new Culler();
                harness.Add(culler);

                harness.Pump();
                Assert.AreEqual(1, culler.Scheduled);
                Assert.AreEqual(0, culler.Applies);
                harness.Pump();
                Assert.AreEqual(1, culler.Applies);
            }

            using (var harness = Harness.Inline())
            {
                var culler = new Culler();
                harness.Add(culler);
                harness.Pump();
                Assert.AreEqual(1, culler.Applies, "inline: the jobs are completed and applied in the same pump");
            }
        }

        private static volatile bool s_LetSpinGo;

        private struct SpinJob : IJob
        {
            public void Execute()
            {
                while (!s_LetSpinGo)
                    Thread.Sleep(1);
            }
        }

        [Background]
        private sealed class Spinner : IBackgroundJob, IBackgroundReleased
        {
            public int Released;

            public bool Gather() => true;

            public JobHandle Schedule() => new SpinJob().Schedule();

            public void Apply()
            {
            }

            public void OnReleased() => Released++;
        }

        [Test]
        public void Jobs_That_Do_Not_End_Are_Waited_For_Only_Within_The_Timeout()
        {
            s_LetSpinGo = false;
            var settings = new BackgroundSettings { mode = BackgroundSettings.ModeBackground, shutdownTimeoutSeconds = 0.2f };
            var harness = new BackgroundTestHarness(settings);
            var spinner = new Spinner();
            try
            {
                harness.Add(spinner);
                harness.Pump();

                var watch = System.Diagnostics.Stopwatch.StartNew();
                harness.Dispose();

                Assert.Less(watch.ElapsedMilliseconds, 2000, "the stop was bounded by its timeout");
                Assert.AreEqual(0, spinner.Released, "arrays still in use by the jobs are not released");
                StringAssert.Contains("Spinner", m_Log.Last("WARN"));
            }
            finally
            {
                s_LetSpinGo = true;
            }
        }

        [Test]
        public void Async_Callbacks_Share_The_Frame_Budget()
        {
            var settings = new BackgroundSettings { mode = BackgroundSettings.ModeInline, frameBudgetMs = 1f };
            using (var harness = new BackgroundTestHarness(settings))
            {
                var shared = SharedOf(harness);
                var called = 0;
                for (var index = 0; index < 3; index++)
                {
                    var pending = (Pending<Frame>)Advice(shared).Invoke(new Call(new Frames(), index));
                    pending.Then(frame =>
                    {
                        called++;
                        Thread.Sleep(3);
                    });
                }

                harness.Pump();
                Assert.AreEqual(1, called, "one callback spent the frame");
                harness.Pump(2);
                Assert.AreEqual(3, called);
            }
        }

        [Test]
        public void A_One_Off_Job_Calls_Back_On_The_Step()
        {
            using (var harness = Harness.Pool())
            {
                var done = 0;
                harness.Registry.Once(default(JobHandle), () => done++);

                Assert.AreEqual(0, done);
                harness.Pump(2);
                Assert.AreEqual(1, done);
            }
        }

        [Test]
        public void The_Loop_Entry_Is_First_In_Update_And_Never_Added_Twice()
        {
            var loop = new PlayerLoopSystem
            {
                subSystemList = new[]
                {
                    new PlayerLoopSystem { type = typeof(UnityEngine.PlayerLoop.PreLateUpdate) },
                    new PlayerLoopSystem
                    {
                        type = typeof(UnityEngine.PlayerLoop.Update),
                        subSystemList = new[] { new PlayerLoopSystem { type = typeof(string) } }
                    }
                }
            };

            var once = BackgroundLoop.WithEntry(loop, () => { });
            var twice = BackgroundLoop.WithEntry(once, () => { });

            var update = twice.subSystemList[1].subSystemList;
            Assert.AreEqual(2, update.Length);
            Assert.AreEqual(BackgroundLoop.Marker, update[0].type);
            Assert.AreEqual(typeof(string), update[1].type);
            Assert.IsNull(twice.subSystemList[0].subSystemList);
            Assert.AreEqual(1, loop.subSystemList[1].subSystemList.Length, "the given loop is not changed");
        }

        [Test]
        public void On_The_Pool_Sending_And_Applying_Rounds_Allocates_Nothing_On_The_Main_Thread()
        {
            var allocated = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Public | BindingFlags.Static);
            if (allocated == null)
                Assert.Ignore("This runtime cannot count a thread's allocations.");
            using (var harness = Harness.Pool())
            {
                var doubler = new Doubler { Record = false };
                var squares = new Squares { Elements = 64, Copy = false };
                harness.Add(doubler);
                harness.Add(squares);
                Assert.IsTrue(harness.PumpUntil(() => doubler.Applies > 1000 && squares.Applies > 1000, 20000));

                // Both kinds of run allocate the same for the measuring itself; they differ by 300 rounds of each
                // computation. The least of several runs: the runtime's own bookkeeping lands in one now and then.
                var few = long.MaxValue;
                var many = long.MaxValue;
                for (var run = 0; run < 3; run++)
                {
                    few = Math.Min(few, Allocated(allocated, harness, doubler, squares, 5));
                    many = Math.Min(many, Allocated(allocated, harness, doubler, squares, 305));
                }

                Assert.LessOrEqual(many - few, 64, "bytes allocated on the main thread by 300 warm rounds of two computations");
            }
        }

        private static long Allocated(MethodInfo allocated, BackgroundTestHarness harness, Doubler doubler, Squares squares, int rounds)
        {
            var before = (long)allocated.Invoke(null, null);
            var doubled = doubler.Applies + rounds;
            var squared = squares.Applies + rounds;
            Assert.IsTrue(harness.PumpUntil(() => doubler.Applies >= doubled && squares.Applies >= squared, 20000));
            return (long)allocated.Invoke(null, null) - before;
        }

        /// <summary>The harness's shared state (its pool and its delivery queue), for the advice under test.</summary>
        private static BackgroundShared SharedOf(BackgroundTestHarness harness)
            => (BackgroundShared)typeof(BackgroundTestHarness)
                .GetField("m_Shared", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(harness);
    }
}
