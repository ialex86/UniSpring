using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UniSpring.Background.Testing;
using UniSpring.DependencyInjection;
using UniSpring.Transactions;

namespace UniSpring.Background.Tests
{
    public sealed class QueueReliabilityTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
        private static BackgroundSettings Settings() => new BackgroundSettings { workers = 1, mode = BackgroundSettings.ModeBackground };

        [TestCase(QueueOverflow.Reject)]
        [TestCase(QueueOverflow.ReplaceLatest)]
        [TestCase(QueueOverflow.DropOldest)]
        public void Bounded_Lane_Never_Drops_Head_Or_Barrier(QueueOverflow policy)
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var harness = new BackgroundTestHarness(Settings()))
            {
                var q = harness.Queue;
                q.Configure("save", new QueueOptions(3, policy));
                var seen = new ConcurrentQueue<int>();
                var head = q.Enqueue("save", () => { entered.Set(); if (!release.Wait(Deadline)) throw new TimeoutException(); seen.Enqueue(1); });
                try
                {
                    Assert.IsTrue(entered.Wait(Deadline));
                    var waiting = q.Enqueue("save", () => seen.Enqueue(2));
                    var barrier = q.Barrier("save");
                    var last = q.Enqueue("save", () => seen.Enqueue(3));
                    Assert.AreEqual(3, q.Snapshot().Single(s => s.Name == "save").Depth);
                    Assert.IsFalse(head.IsDone); Assert.IsFalse(barrier.IsDone);
                    if (policy == QueueOverflow.DropOldest) Assert.IsTrue(waiting.IsCancelled);
                    else Assert.IsInstanceOf<BackgroundQueueFullException>(last.Failure);
                    release.Set();
                    Assert.IsTrue(harness.PumpUntil(() => head.IsDone && waiting.IsDone && last.IsDone && barrier.IsDone && q.Snapshot().Single().Depth == 0));
                    CollectionAssert.AreEqual(policy == QueueOverflow.DropOldest ? new[] { 1, 3 } : new[] { 1, 2 }, seen.ToArray());
                    Assert.IsTrue(barrier.TryTake(out _));
                    Assert.AreEqual(0, q.Snapshot().Single(s => s.Name == "save").Depth);
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        [Test]
        public void Latest_Only_Replaces_Waiting_Equal_Key_Inside_The_Current_Fifo_Suffix()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var harness = new BackgroundTestHarness(Settings()))
            {
                var q = harness.Queue; q.Configure("save", new QueueOptions(5, QueueOverflow.ReplaceLatest));
                var seen = new ConcurrentQueue<int>();
                q.Enqueue("save", () => { entered.Set(); release.Wait(Deadline); });
                try
                {
                    Assert.IsTrue(entered.Wait(Deadline));
                    var before = q.EnqueueLatest("save", "car", () => seen.Enqueue(1));
                    var barrier = q.Barrier("save");
                    var old = q.EnqueueLatest("save", "car", () => seen.Enqueue(2));
                    var other = q.EnqueueLatest("save", "other", () => seen.Enqueue(3));
                    var latest = q.EnqueueLatest("save", "car", () => seen.Enqueue(4));
                    Assert.IsTrue(old.IsCancelled);
                    Assert.IsFalse(before.IsDone);
                    Assert.AreEqual(5, q.Snapshot().Single().Depth);
                    release.Set();
                    Assert.IsTrue(harness.PumpUntil(() => latest.IsDone && barrier.IsDone && before.IsDone && other.IsDone));
                    CollectionAssert.AreEqual(new[] { 1, 3, 4 }, seen.ToArray());
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        [Test]
        public void Cancellation_Immediately_Removes_Waiting_Item_And_Wait_Admission_Makes_Progress()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var harness = new BackgroundTestHarness(Settings()))
            using (var cancel = new CancellationTokenSource())
            {
                var q = harness.Queue; q.Configure("save", new QueueOptions(2, QueueOverflow.Wait));
                int calls = 0;
                q.Enqueue("save", () => { entered.Set(); release.Wait(Deadline); });
                try
                {
                    Assert.IsTrue(entered.Wait(Deadline));
                    var queued = q.Enqueue("save", () => { Interlocked.Increment(ref calls); }, cancellationToken: cancel.Token);
                    var waiting = q.EnqueueAsync("save", (Action)(() => Interlocked.Increment(ref calls)));
                    Assert.IsFalse(waiting.IsCompleted);
                    cancel.Cancel();
                    Assert.IsTrue(queued.IsCancelled);
                    Assert.IsTrue(SpinWait.SpinUntil(() => waiting.IsCompleted, Deadline));
                    Assert.AreEqual(0, calls);
                    Assert.AreEqual(2, q.Snapshot().Single().Depth);
                    release.Set();
                    Assert.IsTrue(harness.PumpUntil(() => waiting.Result.IsDone));
                    Assert.AreEqual(1, calls);
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        [Test]
        public void Cancellation_Withdraws_An_Admitted_Head_That_The_Pool_Has_Not_Taken()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var harness = new BackgroundTestHarness(Settings()))
            using (var token = new CancellationTokenSource())
            {
                var q = harness.Queue; q.Configure("save", new QueueOptions(2));
                var calls = 0;
                q.Enqueue("block", () => { entered.Set(); release.Wait(Deadline); });
                try
                {
                    Assert.IsTrue(entered.Wait(Deadline));
                    var head = q.Enqueue("save", () => { calls++; }, cancellationToken: token.Token);
                    var next = q.Enqueue("save", () => { calls += 10; });
                    token.Cancel();
                    Assert.IsTrue(head.IsCancelled);
                    Assert.AreEqual(1, q.Snapshot().Single(s => s.Name == "save").Depth);
                    release.Set();
                    Assert.IsTrue(harness.PumpUntil(() => next.IsDone));
                    Assert.AreEqual(10, calls);
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        public interface ILatestProbe
        {
            Pending<string> Save(string key, string value);
            Pending<string> Other(string key, string value);
        }
        public sealed class LatestProbe : ILatestProbe
        {
            [Async(Queue = "save", LatestBy = "key")]
            public Pending<string> Save(string key, string value) => Pending.Of(value);
            [Async(Queue = "save", LatestBy = "key")]
            public Pending<string> Other(string key, string value) => Pending.Of(value);
        }

        [Test]
        public void Attribute_Latest_Key_Does_Not_Coalesce_A_Different_Bean_Or_Method()
        {
            var shared = new Internal.BackgroundShared { Inline = true };
            try
            {
                var q = new BackgroundQueue(shared);
                q.Configure("save", new QueueOptions(4, QueueOverflow.ReplaceLatest));
                var advice = new AsyncInterceptor(shared);
                var a = AopProxies.Create<ILatestProbe>(new LatestProbe(), advice);
                var b = AopProxies.Create<ILatestProbe>(new LatestProbe(), advice);
                Pending<string> old = null, otherBean = null, otherMethod = null, latest = null;
                var head = q.Enqueue("save", () =>
                {
                    old = a.Save("key", "old");
                    otherBean = b.Save("key", "bean");
                    otherMethod = a.Other("key", "method");
                    latest = a.Save("key", "new");
                });
                Assert.IsTrue(head.TryTake(out _));
                Assert.IsTrue(old.IsCancelled);
                Assert.IsTrue(otherBean.TryTake(out var bean)); Assert.AreEqual("bean", bean);
                Assert.IsTrue(otherMethod.TryTake(out var method)); Assert.AreEqual("method", method);
                Assert.IsTrue(latest.TryTake(out var value)); Assert.AreEqual("new", value);
            }
            finally { shared.Stop(); shared.Pool.Stop(1000); }
        }

        [Test]
        public void Discard_Releases_The_Waiting_Slot_Without_Executing_The_Body()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var harness = new BackgroundTestHarness(Settings()))
            {
                var q = harness.Queue; q.Configure("save", new QueueOptions(2));
                var calls = 0;
                q.Enqueue("save", () => { entered.Set(); release.Wait(Deadline); });
                try
                {
                    Assert.IsTrue(entered.Wait(Deadline));
                    var abandoned = q.Enqueue("save", () => { calls++; });
                    abandoned.Discard();
                    Assert.IsTrue(abandoned.IsDiscarded);
                    Assert.AreEqual(1, q.Snapshot().Single().Depth);
                    var next = q.Enqueue("save", () => { calls += 10; });
                    release.Set();
                    Assert.IsTrue(harness.PumpUntil(() => next.IsDone));
                    Assert.AreEqual(10, calls);
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        [Test]
        public void Wait_Admission_Is_Cancelled_And_Stop_Does_Not_Run_Bodies()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var harness = new BackgroundTestHarness(Settings()))
            using (var token = new CancellationTokenSource())
            {
                var q = harness.Queue; q.Configure("save", new QueueOptions(1, QueueOverflow.Wait));
                int calls = 0;
                q.Enqueue("save", () => { entered.Set(); release.Wait(Deadline); });
                try
                {
                    Assert.IsTrue(entered.Wait(Deadline));
                    var cancelled = q.EnqueueAsync("save", (Action)(() => calls++), cancellationToken: token.Token);
                    var stopped = q.EnqueueAsync("save", (Action)(() => calls++));
                    token.Cancel();
                    Assert.IsTrue(SpinWait.SpinUntil(() => cancelled.IsCompleted, Deadline));
                    Assert.IsTrue(cancelled.IsCanceled);
                    var watcher = new Thread(() =>
                    {
                        try { SpinWait.SpinUntil(() => stopped.IsCompleted, Deadline); }
                        finally { release.Set(); }
                    }) { IsBackground = true };
                    watcher.Start();
                    try { harness.Dispose(); }
                    finally { release.Set(); watcher.Join(Deadline); }
                    Assert.IsTrue(stopped.IsCompleted);
                    Assert.IsTrue(stopped.Result.IsCancelled);
                    Assert.AreEqual(0, calls);
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        [Test]
        public void AlwaysQueue_Does_Not_Invoke_Inline_And_Updates_Metrics()
        {
            using (var harness = new BackgroundTestHarness())
            {
                var dispatcher = harness.MainThread;
                var task = dispatcher.InvokeAsync(() => 42, alwaysQueue: true);
                Assert.IsFalse(task.IsCompleted);
                Assert.AreEqual(0, dispatcher.Stats.Completed);
                harness.Pump();
                Assert.AreEqual(42, task.Result);
                Assert.AreEqual(1, dispatcher.Stats.Completed);
                Assert.GreaterOrEqual(dispatcher.Stats.TotalMilliseconds, 0);
                Assert.DoesNotThrow(dispatcher.RequireMainThread);
            }
        }

        public interface IProbe
        {
            Task Run(Task work);
            Task Recursive(Func<Task> work);
            Task<int> Load(string key, Task<int> work, CancellationToken token);
            Task<int> Change(string key, Task<int> work, CancellationToken token);
        }
        public sealed class Probe : IProbe
        {
            [SingleFlight]
            [Synchronized]
            [MainThread(AlwaysQueue = true)]
            [Transactional]
            public Task Run(Task work) => work;
            [Synchronized]
            [MainThread(AlwaysQueue = true)]
            public Task Recursive(Func<Task> work) => work();
            [SingleFlight(Key = "key")]
            [Synchronized(Key = "key")]
            [MainThread(AlwaysQueue = true)]
            [Transactional]
            public Task<int> Load(string key, Task<int> work, CancellationToken token) => work;
            [Synchronized(Key = "key")]
            [MainThread(AlwaysQueue = true)]
            [Transactional]
            public Task<int> Change(string key, Task<int> work, CancellationToken token) => work;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void All_Four_Advices_Preserve_Faults_After_MainThread_Dispatch(bool typed)
        {
            using (var harness = new BackgroundTestHarness())
            {
                var sync = new SynchronizedInterceptor(); var flight = new SingleFlightInterceptor();
                try
                {
                    var manager = new AsyncAdviceTests.RecordingManager();
                    var proxy = AopProxies.Create<IProbe>(new Probe(), flight, sync, new MainThreadInterceptor(harness.MainThread), new TransactionInterceptor(manager));
                    var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var errors = new Exception[] { new OperationCanceledException("fault"), new ArgumentException("second") };
                    Task task = typed ? (Task)proxy.Load("typed", gate.Task, default) : proxy.Run(gate.Task);
                    Assert.AreEqual(0, manager.Begins);
                    harness.Pump();
                    Assert.AreEqual(1, manager.Begins);
                    gate.SetException(errors);
                    Assert.IsTrue(harness.PumpUntil(() => task.IsCompleted));
                    Assert.IsTrue(task.IsFaulted);
                    CollectionAssert.AreEqual(errors, task.Exception.InnerExceptions);
                    Assert.AreEqual(0, manager.Commits);
                    Assert.AreEqual(1, manager.Rollbacks);
                    var recursive = proxy.Recursive(() => proxy.Recursive(() => Task.CompletedTask));
                    Assert.IsTrue(harness.PumpUntil(() => recursive.IsCompleted));
                    Assert.Throws<InvalidOperationException>(() => recursive.GetAwaiter().GetResult());
                }
                finally { sync.Stop(); flight.Stop(); }
            }
        }
        [Test]
        public void Many_Concurrent_Consumers_Of_Combined_Advice_Open_Exactly_One_Transaction_Per_Key()
        {
            using (var harness = new BackgroundTestHarness())
            {
                var sync = new SynchronizedInterceptor(); var flight = new SingleFlightInterceptor();
                var gates = Enumerable.Range(0, 8).Select(_ => new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
                try
                {
                    var manager = new AsyncAdviceTests.RecordingManager();
                    var proxy = AopProxies.Create<IProbe>(new Probe(), flight, sync, new MainThreadInterceptor(harness.MainThread), new TransactionInterceptor(manager));
                    var tasks = new Task<int>[gates.Length * 32];
                    // Actual concurrent submissions before the dispatcher pump; each key gets one producer.
                    var submitters = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
                    {
                        var start = worker * (tasks.Length / 4);
                        var end = start + tasks.Length / 4;
                        for (var i = start; i < end; i++)
                            tasks[i] = proxy.Load((i % gates.Length).ToString(), gates[i % gates.Length].Task, default);
                    })).ToArray();
                    Assert.IsTrue(Task.WaitAll(submitters, Deadline));
                    Assert.AreEqual(0, manager.Begins);
                    harness.Pump();
                    Assert.AreEqual(gates.Length, manager.Begins);
                    for (var key = 0; key < gates.Length; key++) gates[key].SetResult(key);
                    Assert.IsTrue(harness.PumpUntil(() => tasks.All(task => task.IsCompleted)));
                    for (var i = 0; i < tasks.Length; i++) Assert.AreEqual(i % gates.Length, tasks[i].Result);
                    Assert.AreEqual(gates.Length, manager.Commits);
                    Assert.IsEmpty(sync.SynchronizedLocks());
                }
                finally { foreach (var gate in gates) gate.TrySetResult(0); sync.Stop(); flight.Stop(); }
            }
        }

        [Test]
        public void Waiting_Lock_Cancellation_And_Queued_Dispatch_Shutdown_Do_Not_Open_Transactions()
        {
            var old = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            using (var harness = new BackgroundTestHarness())
            using (var cancellation = new CancellationTokenSource())
            {
                var sync = new SynchronizedInterceptor();
                var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task<int> running = null;
                try
                {
                    var manager = new AsyncAdviceTests.RecordingManager();
                    var proxy = AopProxies.Create<IProbe>(new Probe(), sync, new MainThreadInterceptor(harness.MainThread), new TransactionInterceptor(manager));
                    running = proxy.Change("a", gate.Task, default);
                    harness.Pump();
                    var waiter = proxy.Change("a", Task.FromResult(2), cancellation.Token);
                    var dispatch = proxy.Change("b", Task.FromResult(3), default);
                    cancellation.Cancel();
                    Assert.IsTrue(SpinWait.SpinUntil(() => waiter.IsCompleted, Deadline));
                    Assert.IsTrue(waiter.IsCanceled);
                    Assert.AreEqual(1, manager.Begins);
                    harness.Dispose(); sync.Stop();
                    Assert.IsTrue(SpinWait.SpinUntil(() => dispatch.IsCompleted, Deadline));
                    Assert.IsTrue(dispatch.IsCanceled);
                    gate.SetResult(1);
                    Assert.IsTrue(SpinWait.SpinUntil(() => running.IsCompleted, Deadline));
                    Assert.AreEqual(1, running.Result);
                    Assert.AreEqual(1, manager.Begins);
                    Assert.AreEqual(1, manager.Commits);
                    Assert.IsEmpty(sync.SynchronizedLocks());
                }
                finally
                {
                    gate.TrySetResult(1);
                    if (running != null) SpinWait.SpinUntil(() => running.IsCompleted, Deadline);
                    sync.Stop(); SynchronizationContext.SetSynchronizationContext(old);
                }
            }
        }
    }
}
