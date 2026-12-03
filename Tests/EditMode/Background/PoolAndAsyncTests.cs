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
        public void Minimum_Queue_Intervals_Do_Not_Starve_Any_Priority()
        {
            var pool = new WorkerPool(4);
            pool.Configure(1, ThreadPriority.Normal, 2, 2);
            var order = new List<string>();
            using (var gate = new ManualResetEventSlim(false))
            {
                try
                {
                    pool.Enqueue(new Note(order, "blocker", gate), BackgroundPriority.High);
                    Assert.IsTrue(Until(() => pool.Busy == 1));
                    for (var index = 0; index < 12; index++)
                    {
                        pool.Enqueue(new Note(order, "H" + index), BackgroundPriority.High);
                        pool.Enqueue(new Note(order, "N" + index), BackgroundPriority.Normal);
                        pool.Enqueue(new Note(order, "L" + index), BackgroundPriority.Low);
                    }
                    gate.Set();
                    Assert.IsTrue(Until(() => { lock (order) return order.Count == 37; }));
                    Assert.LessOrEqual(order.IndexOf("H0"), 4);
                    Assert.LessOrEqual(order.IndexOf("N0"), 5);
                    Assert.LessOrEqual(order.IndexOf("L0"), 5);
                    Assert.LessOrEqual(order.IndexOf("H5"), 20);
                    Assert.LessOrEqual(order.IndexOf("N5"), 22);
                    Assert.LessOrEqual(order.IndexOf("L5"), 22);
                }
                finally
                {
                    gate.Set();
                    pool.Stop(2000);
                }
            }
        }

        [Test]
        public void Dynamic_Intervals_Keep_Fifo_And_Bounded_Progress_For_All_Queues()
        {
            var pool = new WorkerPool(4);
            pool.Configure(1, ThreadPriority.Normal, 8, 4);
            var order = new List<string>();
            using (var gate = new ManualResetEventSlim(false))
            {
                try
                {
                    pool.Enqueue(new Note(order, "blocker", gate), BackgroundPriority.High);
                    Assert.IsTrue(Until(() => pool.Busy == 1));
                    for (var index = 0; index < 25; index++)
                    {
                        pool.Enqueue(new Note(order, "H" + index), BackgroundPriority.High);
                        pool.Enqueue(new Note(order, "N" + index), BackgroundPriority.Normal);
                        pool.Enqueue(new Note(order, "L" + index), BackgroundPriority.Low);
                    }
                    pool.Configure(1, ThreadPriority.Normal, 2, 2);
                    gate.Set();
                    Assert.IsTrue(Until(() => { lock (order) return order.Count == 76; }));
                    foreach (var priority in new[] { "H", "N", "L" })
                    {
                        for (var index = 1; index < 15; index++)
                        {
                            Assert.Greater(order.IndexOf(priority + index), order.IndexOf(priority + (index - 1)),
                                "FIFO within " + priority);
                            Assert.LessOrEqual(order.IndexOf(priority + index) - order.IndexOf(priority + (index - 1)), 8,
                                "bounded hand-outs for " + priority);
                        }
                    }
                }
                finally
                {
                    gate.Set();
                    pool.Stop(2000);
                }
            }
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
            public volatile int Thread;
            public bool Fail;
            public ManualResetEventSlim Gate;
            public Pending<Frame> Inner;

            [Async(Priority = BackgroundPriority.Low)]
            public Pending<Frame> Make(int beams)
            {
                Thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                Gate?.Wait();
                if (Fail)
                    throw new InvalidOperationException("frame");
                if (Inner != null)
                    return Inner;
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
        public void Inline_Async_After_Stop_Is_Cancelled_Without_Running()
        {
            var harness = new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeInline });
            var shared = SharedOf(harness);
            harness.Dispose();
            var frames = new Frames();
            var refused = (Pending<Frame>)Advice(shared).Invoke(new Call(frames, 2));
            Assert.IsTrue(refused.IsDone);
            Assert.IsTrue(refused.IsCancelled);
            Assert.AreEqual(0, frames.Thread);
        }

        [Test]
        public void Shutdown_Cancels_Running_Async_And_Suppresses_Callbacks()
        {
            using (var gate = new ManualResetEventSlim(false))
            {
                var harness = new BackgroundTestHarness(new BackgroundSettings
                {
                    mode = BackgroundSettings.ModeBackground, workers = 1, shutdownTimeoutSeconds = 0f
                });
                try
                {
                    var frames = new Frames { Gate = gate };
                    var called = 0;
                    var pending = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(frames, 1));
                    pending.Then(_ => called++).Catch(_ => called++);
                    Assert.IsTrue(harness.PumpUntil(() => frames.Thread != 0));
                    harness.Dispose();
                    Assert.IsTrue(pending.IsDone);
                    Assert.IsTrue(pending.IsCancelled);
                    gate.Set();
                    Assert.IsTrue(harness.PumpUntil(() => harness.Stats.Pool.Threads == 0));
                    pending.Then(_ => called++).Catch(_ => called++);
                    harness.Pump();
                    Assert.AreEqual(0, called);
                    Assert.IsInstanceOf<OperationCanceledException>(pending.Failure);
                }
                finally
                {
                    gate.Set();
                    harness.Dispose();
                }
            }
        }

        [Test]
        public void Following_Observes_Already_Completed_And_Failed_Results()
        {
            var inner = new Pending<Frame>(null);
            var value = new Frame { Beams = 37 };
            inner.Complete(value);
            var outer = new Pending<Frame>(null);
            Frame received = null;
            outer.Follow(inner);
            outer.Then(result => received = result);
            Assert.AreSame(value, received);
            var error = new InvalidOperationException("expected failure");
            var failed = new Pending<Frame>(null);
            failed.Fail(error);
            var follower = new Pending<Frame>(null);
            follower.Follow(failed);
            Assert.IsTrue(follower.IsDone);
            Assert.AreSame(error, follower.Failure);
        }

        [Test]
        public void Inner_Completion_And_Subscription_Are_Atomic()
        {
            for (var iteration = 0; iteration < 100; iteration++)
            {
                var inner = new Pending<Frame>(null);
                var outer = new Pending<Frame>(null);
                var value = new Frame { Beams = iteration };
                using (var gate = new Barrier(2))
                {
                    var complete = System.Threading.Tasks.Task.Run(() =>
                    {
                        gate.SignalAndWait();
                        inner.Complete(value);
                    });
                    gate.SignalAndWait();
                    outer.Follow(inner);
                    Assert.IsTrue(complete.Wait(5000));
                }
                Frame received = null;
                outer.Then(result => received = result);
                Assert.IsTrue(outer.IsDone);
                Assert.AreSame(value, received);
                Assert.IsNull(outer.Failure);
            }
        }

        [Test]
        public void Inner_Success_Survives_Discard_Before_Main_Thread_Delivery()
        {
            using (var harness = Harness.Inline())
            {
                var shared = SharedOf(harness);
                var inner = new Pending<Frame>(shared);
                var outer = new Pending<Frame>(shared);
                var value = new Frame { Beams = 15 };
                Frame received = null;
                var innerCalls = 0;
                inner.Then(_ => innerCalls++);
                outer.Follow(inner);
                outer.Then(result => received = result);
                inner.Complete(value);
                inner.Discard();
                Assert.IsTrue(outer.IsDone, "the internal result is published before delivery");
                harness.Pump(3);
                Assert.AreSame(value, received);
                Assert.AreEqual(0, innerCalls);
            }
        }

        [Test]
        public void A_Throwing_User_Callback_Does_Not_Prevent_Followers_Or_Other_Callbacks()
        {
            var inner = new Pending<Frame>(null);
            var outer = new Pending<Frame>(null);
            var value = new Frame();
            var innerCalls = 0;
            var outerCalls = 0;
            inner.Then(_ => throw new InvalidOperationException("expected callback failure"));
            inner.Then(_ => innerCalls++);
            outer.Follow(inner);
            outer.Then(result => { if (ReferenceEquals(result, value)) outerCalls++; });
            inner.Complete(value);
            Assert.IsTrue(outer.IsDone);
            Assert.AreEqual(1, innerCalls);
            Assert.AreEqual(1, outerCalls);
        }

        [Test]
        public void Stopping_The_Inner_Container_Cancels_An_External_Follower()
        {
            var harness = Harness.Inline();
            var waiting = new Pending<Frame>(null);
            var follower = new Pending<Frame>(null);
            try
            {
                var inner = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(new Frames { Inner = waiting }, 1));
                follower.Follow(inner);
                harness.Dispose();
                Assert.IsTrue(inner.IsCancelled);
                Assert.IsTrue(follower.IsCancelled);
                Assert.IsInstanceOf<OperationCanceledException>(follower.Failure);
                waiting.Complete(new Frame());
                Assert.IsTrue(follower.IsCancelled);
            }
            finally { harness.Dispose(); }
        }

        [Test]
        public void Stopping_The_Outer_Container_Detaches_The_Internal_Follower()
        {
            var harness = Harness.Inline();
            var inner = new Pending<Frame>(null);
            try
            {
                var outer = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(new Frames { Inner = inner }, 1));
                var field = typeof(Pending<Frame>).GetField("m_Followers", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(field.GetValue(inner));
                harness.Dispose();
                Assert.IsTrue(outer.IsCancelled);
                Assert.IsNull(field.GetValue(inner), "the waiting inner must not retain a stopped outer");
            }
            finally { harness.Dispose(); }
        }

        [Test]
        public void Stop_Clears_A_Callback_Queued_After_The_First_Delivery()
        {
            var harness = Harness.Inline();
            try
            {
                var pending = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(new Frames(), 1));
                harness.Pump();
                var called = 0;
                pending.Then(_ => called++);
                harness.Dispose();
                harness.Pump();
                var field = typeof(Pending<Frame>).GetField("m_Then", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNull(field.GetValue(pending));
                Assert.AreEqual(0, called);
            }
            finally { harness.Dispose(); }
        }

        [Test]
        public void Pending_Termination_Is_One_Shot_Under_Competing_Completion_Discard_And_Stop()
        {
            for (var iteration = 0; iteration < 64; iteration++)
            {
                var inner = new Pending<Frame>(null);
                var outer = new Pending<Frame>(null);
                var downstream = new Pending<Frame>(null);
                outer.Follow(inner);
                downstream.Follow(outer);
                using (var gate = new ManualResetEventSlim(false))
                {
                    var tasks = new[]
                    {
                        System.Threading.Tasks.Task.Run(() => { gate.Wait(); inner.Complete(new Frame()); }),
                        System.Threading.Tasks.Task.Run(() => { gate.Wait(); inner.Fail(new InvalidOperationException("race")); }),
                        System.Threading.Tasks.Task.Run(() => { gate.Wait(); inner.Discard(); }),
                        System.Threading.Tasks.Task.Run(() => { gate.Wait(); outer.CancelForStop(); })
                    };
                    gate.Set();
                    Assert.IsTrue(System.Threading.Tasks.Task.WaitAll(tasks, 5000));
                }
                Assert.IsTrue(inner.IsDone || inner.IsDiscarded);
                Assert.IsTrue(outer.IsDone || outer.IsDiscarded);
                Assert.IsTrue(downstream.IsDone || downstream.IsDiscarded);
                var error = downstream.Failure;
                inner.Complete(new Frame());
                inner.Fail(new InvalidOperationException("too late"));
                Assert.AreSame(error, downstream.Failure);
                var field = typeof(Pending<Frame>).GetField("m_Followers", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNull(field.GetValue(inner));
                Assert.IsNull(field.GetValue(outer));
            }
        }

        [Test]
        public void Pending_Rejects_Direct_And_Indirect_Cycles()
        {
            var self = new Pending<Frame>(null);
            self.Follow(self);
            Assert.IsTrue(self.IsDone);
            Assert.IsInstanceOf<InvalidOperationException>(self.Failure);
            var a = new Pending<Frame>(null);
            var b = new Pending<Frame>(null);
            var c = new Pending<Frame>(null);
            a.Follow(b);
            b.Follow(c);
            c.Follow(a);
            foreach (var pending in new[] { a, b, c })
            {
                Assert.IsTrue(pending.IsDone);
                Assert.IsInstanceOf<InvalidOperationException>(pending.Failure);
            }
        }

        [Test]
        public void Long_Follow_Chain_Completes_Without_Recursive_Delivery()
        {
            var nodes = new Pending<Frame>[2048];
            for (var i = 0; i < nodes.Length; i++) nodes[i] = new Pending<Frame>(null);
            for (var i = 0; i < nodes.Length - 1; i++) nodes[i].Follow(nodes[i + 1]);
            var value = new Frame();
            nodes[nodes.Length - 1].Complete(value);
            foreach (var node in nodes) Assert.IsTrue(node.IsDone);
            Frame received = null;
            nodes[0].Then(result => received = result);
            Assert.AreSame(value, received);
        }

        [Background]
        private sealed class ReentrantManagedOwner : IBackground<NumberInput, NumberOutput>, IBackgroundReleased
        {
            public string Phase;
            public Action Stop;
            public Unity.Collections.NativeArray<int> Data =
                new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Persistent);
            public int Released;
            public bool SafeAfterStop;
            private void RunPhase(string phase)
            {
                if (Phase != phase) return;
                Stop();
                SafeAfterStop = Released == 0 && Data.IsCreated;
                if (SafeAfterStop) Data[0] = 42;
            }
            public bool Gather(NumberInput input) { RunPhase("gather"); return true; }
            public void Compute(NumberInput input, NumberOutput output) => RunPhase("compute");
            public void Apply(NumberOutput output) => RunPhase("apply");
            public void OnReleased() { Released++; if (Data.IsCreated) Data.Dispose(); }
        }

        [TestCase("gather")]
        [TestCase("compute")]
        [TestCase("apply")]
        public void Reentrant_Stop_Does_Not_Release_An_Executing_Managed_Callback(string phase)
        {
            var owner = new ReentrantManagedOwner { Phase = phase };
            var harness = Harness.Inline();
            try
            {
                owner.Stop = () =>
                {
                    harness.Dispose();
                    harness.Pump(); // Force a nested global retirement pump before the callback returns.
                };
                harness.Add(owner);
                harness.Pump();
                Assert.IsTrue(owner.SafeAfterStop, "resources were retained until the callback returned");
                Assert.IsTrue(harness.PumpUntil(() => owner.Released == 1));
                Assert.IsFalse(owner.Data.IsCreated);
                harness.Pump(3);
                Assert.AreEqual(1, owner.Released);
            }
            finally
            {
                harness.Dispose();
                harness.Pump(4);
                if (owner.Data.IsCreated) owner.Data.Dispose();
            }
        }

        [Background]
        private sealed class ReentrantJobOwner : IBackgroundJob, IBackgroundReleased
        {
            public Action Stop;
            public Unity.Collections.NativeArray<int> Data =
                new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Persistent);
            public JobHandle Handle;
            public int Released;
            public int Applied;
            public bool SafeAfterStop;
            public bool Gather() => true;
            public JobHandle Schedule()
            {
                Handle = new WriteNativeJob { Data = Data }.Schedule();
                Stop();
                SafeAfterStop = Released == 0 && Data.IsCreated;
                return Handle;
            }
            public void Apply() => Applied++;
            public void OnReleased() { Released++; if (Data.IsCreated) Data.Dispose(); }
        }

        [TestCase(BackgroundSettings.ModeBackground)]
        [TestCase(BackgroundSettings.ModeInline)]
        public void Reentrant_Stop_In_Schedule_Waits_For_The_Returned_Job_Handle(string mode)
        {
            var owner = new ReentrantJobOwner();
            var harness = new BackgroundTestHarness(new BackgroundSettings { mode = mode, workers = 1 });
            try
            {
                owner.Stop = () => { harness.Dispose(); harness.Pump(); };
                harness.Add(owner);
                harness.Pump();
                Assert.IsTrue(owner.SafeAfterStop);
                owner.Handle.Complete();
                Assert.IsTrue(harness.PumpUntil(() => owner.Released == 1));
                Assert.AreEqual(0, owner.Applied);
                Assert.IsFalse(owner.Data.IsCreated);
                harness.Pump(3);
                Assert.AreEqual(1, owner.Released);
            }
            finally
            {
                owner.Handle.Complete();
                harness.Dispose();
                harness.Pump(4);
                if (owner.Data.IsCreated) owner.Data.Dispose();
            }
        }

        [Test]
        public void Async_Follows_An_Inner_Result_That_Completes_Later()
        {
            using (var harness = Harness.Inline())
            {
                var inner = new Pending<Frame>(null);
                var outer = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(new Frames { Inner = inner }, 1));
                Frame received = null;
                outer.Then(result => received = result);
                Assert.IsFalse(outer.IsDone);
                inner.Complete(new Frame { Beams = 19 });
                Assert.IsTrue(outer.IsDone);
                harness.Pump();
                Assert.AreEqual(19, received.Beams);
            }
        }

        [Test]
        public void A_Callback_That_Requeues_Itself_Does_Not_Loop_Within_One_Frame()
        {
            using (var harness = Harness.Inline())
            {
                var pending = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(new Frames(), 1));
                var called = 0;
                Action<Frame> callback = null;
                callback = _ =>
                {
                    called++;
                    if (called < 20)
                        pending.Then(callback);
                };
                pending.Then(callback);
                harness.Pump();
                Assert.LessOrEqual(called, 2, "only the ready queue snapshot may run this frame");
                harness.Pump(19);
                Assert.AreEqual(20, called);
            }
        }

        [Test]
        public void Shutdown_Detaches_An_Unfinished_Inner_Result()
        {
            var harness = Harness.Inline();
            var inner = new Pending<Frame>(null);
            try
            {
                var outer = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(new Frames { Inner = inner }, 1));
                harness.Dispose();
                Assert.IsTrue(outer.IsCancelled);
                var callbacks = typeof(Pending<Frame>).GetField("m_Then", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNull(callbacks.GetValue(inner), "the inner result must not retain a stopped caller");
                inner.Complete(new Frame { Beams = 1 });
                Assert.IsTrue(outer.IsCancelled, "late completion does not replace cancellation");
            }
            finally { harness.Dispose(); }
        }

        [Test]
        public void Discarding_An_Inner_Result_Cancels_Its_Follower()
        {
            using (var harness = Harness.Inline())
            {
                var inner = new Pending<Frame>(null);
                var outer = (Pending<Frame>)Advice(SharedOf(harness)).Invoke(new Call(new Frames { Inner = inner }, 1));
                inner.Discard();
                Assert.IsTrue(outer.IsCancelled);
                Assert.IsTrue(outer.IsDone);
                harness.Pump();
                Assert.AreEqual(0, m_Log.Count("ERROR"));
            }
        }

        [Test]
        public void Removing_In_Gather_Or_Apply_Does_Not_Start_Another_Round_Or_Release_Twice()
        {
            using (var harness = Harness.Inline())
            {
                var gathered = new OwningDoubler();
                IDisposable first = null;
                gathered.OnGather = () => first.Dispose();
                first = harness.Add(gathered);
                try
                {
                    harness.Pump(2);
                    Assert.AreEqual(0, gathered.Computes);
                    Assert.AreEqual(1, gathered.Released);
                    first.Dispose();
                }
                finally { first.Dispose(); }

                var applied = new OwningDoubler();
                IDisposable second = null;
                applied.OnApply = () => second.Dispose();
                second = harness.Add(applied);
                try
                {
                    harness.Pump(2);
                    Assert.AreEqual(1, applied.Applies);
                    Assert.AreEqual(1, applied.Released);
                }
                finally { second.Dispose(); }
            }
        }

        [Test]
        public void Repeated_Registrations_Async_And_Worker_Resizing_Shut_Down_Cleanly()
        {
            var harness = new BackgroundTestHarness(new BackgroundSettings
            {
                mode = BackgroundSettings.ModeBackground, workers = 2
            });
            var owners = new List<OwningDoubler>();
            var pending = new List<Pending<Frame>>();
            try
            {
                var advice = Advice(SharedOf(harness));
                for (var index = 0; index < 40; index++)
                {
                    harness.Settings.Apply(new BackgroundSettings
                    {
                        mode = index % 5 == 0 ? BackgroundSettings.ModeInline : BackgroundSettings.ModeBackground,
                        workers = index % 3 + 1
                    });
                    var owner = new OwningDoubler();
                    owners.Add(owner);
                    var registration = harness.Add(owner);
                    harness.Pump();
                    pending.Add((Pending<Frame>)advice.Invoke(new Call(new Frames(), index)));
                    registration.Dispose();
                }
                Assert.IsTrue(harness.PumpUntil(() =>
                {
                    foreach (var result in pending)
                        if (!result.IsDone)
                            return false;
                    foreach (var owner in owners)
                        if (owner.Released != 1)
                            return false;
                    return true;
                }));
                foreach (var owner in owners)
                    Assert.AreEqual(1, owner.Released);
            }
            finally
            {
                harness.Dispose();
                Assert.IsTrue(harness.PumpUntil(() => harness.Stats.Pool.Threads == 0));
            }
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
            public JobHandle Handle;

            public bool Gather() => true;

            public JobHandle Schedule() => Handle = new SpinJob().Schedule();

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
                spinner.Handle.Complete();
                BackgroundLoop.PumpRetired();
            }
        }

        private struct WriteNativeJob : IJob
        {
            public Unity.Collections.NativeArray<int> Data;
            public void Execute() => Data[0] = 42;
        }

        private static volatile bool s_ReleaseNative;

        private struct DelayedNativeJob : IJob
        {
            public Unity.Collections.NativeArray<int> Data;
            public void Execute()
            {
                while (!s_ReleaseNative)
                    Thread.Sleep(1);
                Data[0] = 42;
            }
        }

        [Background]
        private sealed class DelayedNativeOwner : IBackgroundJob, IBackgroundReleased
        {
            public Unity.Collections.NativeArray<int> Data =
                new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Persistent);
            public JobHandle Handle;
            public int Released;
            public int Applied;
            public bool Gather() => true;
            public JobHandle Schedule() => Handle = new DelayedNativeJob { Data = Data }.Schedule();
            public void Apply() => Applied++;
            public void OnReleased() { Data.Dispose(); Released++; }
        }

        [Test]
        public void One_Off_Native_Job_Cleans_Up_After_Late_Shutdown_Without_Delivery()
        {
            s_ReleaseNative = false;
            var data = new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Persistent);
            var handle = new DelayedNativeJob { Data = data }.Schedule();
            var harness = new BackgroundTestHarness(new BackgroundSettings { shutdownTimeoutSeconds = 0f });
            var done = 0;
            var cleanup = 0;
            try
            {
                harness.Registry.Once(handle, () => done++, () =>
                {
                    data.Dispose();
                    cleanup++;
                });
                harness.Dispose();
                Assert.AreEqual(0, done);
                Assert.AreEqual(0, cleanup);
                s_ReleaseNative = true;
                handle.Complete();
                BackgroundLoop.PumpRetired();
                Assert.AreEqual(1, cleanup);
                Assert.AreEqual(0, done);
            }
            finally
            {
                s_ReleaseNative = true;
                if (data.IsCreated)
                    handle.Complete();
                BackgroundLoop.PumpRetired();
                if (data.IsCreated)
                    data.Dispose();
                harness.Dispose();
            }
        }

        [Test]
        public void Shutdown_Uses_One_Deadline_For_Managed_Jobs_And_One_Off_Work()
        {
            s_ReleaseNative = false;
            var data = new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Persistent);
            var once = new DelayedNativeJob { Data = data }.Schedule();
            var owner = new DelayedNativeOwner();
            using (var gate = new ManualResetEventSlim(false))
            {
                var harness = new BackgroundTestHarness(new BackgroundSettings
                {
                    mode = BackgroundSettings.ModeBackground, workers = 1, shutdownTimeoutSeconds = 0.12f
                });
                var managed = new Doubler { Gate = gate };
                var cleaned = 0;
                try
                {
                    harness.Add(managed);
                    harness.Add(owner);
                    harness.Registry.Once(once, () => Assert.Fail("delivered during stop"), () =>
                    {
                        data.Dispose();
                        cleaned++;
                    });
                    harness.Pump();
                    Assert.IsTrue(harness.PumpUntil(() => managed.Computes == 1));
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    harness.Dispose();
                    Assert.Less(watch.ElapsedMilliseconds, 900, "each phase must use the remaining deadline");
                    Assert.AreEqual(0, owner.Released);
                    Assert.AreEqual(0, cleaned);
                }
                finally
                {
                    gate.Set();
                    s_ReleaseNative = true;
                    owner.Handle.Complete();
                    once.Complete();
                    for (var frame = 0; frame < 10; frame++)
                        BackgroundLoop.PumpRetired();
                    if (owner.Data.IsCreated)
                        owner.Data.Dispose();
                    if (data.IsCreated)
                        data.Dispose();
                    harness.Dispose();
                }
                Assert.AreEqual(1, cleaned);
                Assert.AreEqual(1, owner.Released);
            }
        }

        [Test]
        public void Late_Job_Releases_Native_Memory_After_Shutdown_Without_Applying()
        {
            s_ReleaseNative = false;
            var owner = new DelayedNativeOwner();
            var harness = new BackgroundTestHarness(new BackgroundSettings
            {
                mode = BackgroundSettings.ModeBackground, shutdownTimeoutSeconds = 0f
            });
            try
            {
                harness.Add(owner);
                harness.Pump();
                harness.Dispose();
                Assert.AreEqual(0, owner.Released);
                // Simulate the SubsystemRegistration reset used by Play Mode with Domain Reload disabled.
                typeof(BackgroundLoop).GetMethod("Reset", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
                s_ReleaseNative = true;
                if (owner.Data.IsCreated)
                    owner.Handle.Complete();
                BackgroundLoop.PumpRetired();
                Assert.AreEqual(1, owner.Released);
                Assert.AreEqual(0, owner.Applied);
                Assert.IsFalse(owner.Data.IsCreated);
            }
            finally
            {
                s_ReleaseNative = true;
                owner.Handle.Complete();
                BackgroundLoop.PumpRetired();
                if (owner.Data.IsCreated)
                    owner.Data.Dispose();
                harness.Dispose();
            }
        }

        [Test]
        public void Same_Target_Cannot_Join_Again_While_Its_Old_Round_Is_Retiring()
        {
            var owner = new DelayedNativeOwner();
            s_ReleaseNative = false;
            using (var harness = new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeBackground }))
            {
                try
                {
                    var registration = harness.Add(owner);
                    harness.Pump();
                    registration.Dispose();
                    StringAssert.Contains("retiring", Assert.Throws<InvalidOperationException>(() => harness.Add(owner)).Message);
                    s_ReleaseNative = true;
                    owner.Handle.Complete();
                    Assert.IsTrue(harness.PumpUntil(() => owner.Released == 1));
                    Assert.AreEqual(0, owner.Applied);
                }
                finally
                {
                    s_ReleaseNative = true;
                    if (owner.Data.IsCreated)
                        owner.Handle.Complete();
                    BackgroundLoop.PumpRetired();
                    if (owner.Data.IsCreated)
                        owner.Data.Dispose();
                }
            }
        }

        [Background]
        private sealed class NativeOwner : IBackgroundJob, IBackgroundReleased
        {
            public Unity.Collections.NativeArray<int> Data =
                new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Persistent);
            public JobHandle Handle;
            public int Released;
            public int Applied;
            public bool Gather() => true;
            public JobHandle Schedule() => Handle = new WriteNativeJob { Data = Data }.Schedule();
            public void Apply() => Applied++;
            public void OnReleased()
            {
                Data.Dispose();
                Released++;
            }
        }

        [Test]
        public void Removing_A_Job_Returns_Native_Array_Ownership_Before_Release()
        {
            var owner = new NativeOwner();
            try
            {
                using (var harness = new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeBackground }))
                {
                    var registration = harness.Add(owner);
                    harness.Pump();
                    registration.Dispose();
                    Assert.IsTrue(harness.PumpUntil(() => owner.Released == 1));
                    Assert.AreEqual(0, owner.Applied);
                    Assert.IsFalse(owner.Data.IsCreated);
                }
            }
            finally
            {
                if (owner.Data.IsCreated)
                {
                    owner.Handle.Complete();
                    owner.Data.Dispose();
                }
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
            var beforeProbe = (long)allocated.Invoke(null, null);
            var probe = new byte[16384];
            GC.KeepAlive(probe);
            if ((long)allocated.Invoke(null, null) <= beforeProbe)
                Assert.Ignore("Unity Mono returns no allocation delta for a 16 KiB control allocation.");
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
