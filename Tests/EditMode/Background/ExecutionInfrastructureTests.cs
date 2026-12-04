using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UniSpring.Background.Testing;
using UniSpring.DependencyInjection;
using UniSpring.Transactions;

namespace UniSpring.Background.Tests
{
    [TestFixture]
    public sealed class ExecutionInfrastructureTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
        private static BackgroundSettings Settings() => new BackgroundSettings { workers = 2, mode = BackgroundSettings.ModeBackground };

        [Test]
        public void Named_Queue_Is_Fifo_Across_Priorities_And_Other_Lanes_Can_Progress()
        {
            if (Environment.ProcessorCount < 2)
                Assert.Ignore("Independent lanes need two available workers for this test.");
            using (var harness = new BackgroundTestHarness(Settings()))
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var queue = harness.Queue;
                var seen = new ConcurrentQueue<int>();
                var first = queue.Enqueue("save", () =>
                {
                    entered.Set();
                    if (!release.Wait(Timeout)) throw new TimeoutException();
                    seen.Enqueue(1);
                }, BackgroundPriority.Low);
                try
                {
                    Assert.IsTrue(entered.Wait(Timeout));
                    var second = queue.Enqueue("save", () => seen.Enqueue(2), BackgroundPriority.High);
                    var barrier = queue.Barrier("save");
                    var independent = queue.Enqueue("other", () => "ok");
                    Assert.IsTrue(harness.PumpUntil(() => independent.IsDone));
                    Assert.IsTrue(independent.TryTake(out var value));
                    Assert.AreEqual("ok", value);
                    Assert.IsFalse(second.IsDone);
                    Assert.IsFalse(barrier.IsDone);
                    release.Set();
                    Assert.IsTrue(harness.PumpUntil(() => barrier.IsDone));
                    Assert.IsTrue(first.IsDone && second.IsDone);
                    CollectionAssert.AreEqual(new[] { 1, 2 }, seen.ToArray());
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        [Test]
        public void Inline_Queue_Drains_Reentrant_Submissions_And_Continues_After_Failure()
        {
            using (var harness = new BackgroundTestHarness())
            {
                var queue = harness.Queue;
                var seen = new ConcurrentQueue<int>();
                Pending<object> nested = null;
                var first = queue.Enqueue("save", () =>
                {
                    nested = queue.Enqueue("save", () => seen.Enqueue(2));
                    Assert.IsFalse(nested.IsDone);
                    seen.Enqueue(1);
                    throw new InvalidOperationException("expected queue failure");
                });
                Assert.IsInstanceOf<InvalidOperationException>(first.Failure);
                Assert.IsTrue(nested.IsDone);
                CollectionAssert.AreEqual(new[] { 1, 2 }, seen.ToArray());
                harness.Pump();
            }
        }

        [TestCase("task")]
        [TestCase("pending")]
        [TestCase("value-task")]
        public void Queue_Rejects_Boxed_Awaitables_Without_Poisoning_The_Lane(string shape)
        {
            using (var harness = new BackgroundTestHarness())
            {
                object value = Task.FromResult(1);
                if (shape == "pending")
                    value = Pending.Of("result");
                if (shape == "value-task")
                    value = new ValueTask<int>(1);

                var rejected = harness.Queue.Enqueue<object>("save", () => value);
                Assert.IsTrue(rejected.IsDone);
                Assert.IsInstanceOf<InvalidOperationException>(rejected.Failure);
                Assert.IsFalse(rejected.TryTake(out _));

                var next = harness.Queue.Enqueue<object>("save", () => "finished");
                Assert.IsTrue(next.TryTake(out var result));
                Assert.AreEqual("finished", result);
                harness.Pump();
            }
        }

        [Test]
        public void Dispatcher_Rejects_Async_Void_In_A_Multicast_Action_Before_Any_Body_Runs()
        {
            using (var harness = new BackgroundTestHarness())
            {
                var calls = 0;
                Action callback = () => calls++;
                callback += async () =>
                {
                    calls++;
                    await Task.CompletedTask;
                };

                Assert.Throws<ArgumentException>(() => harness.MainThread.InvokeAsync(callback));
                Assert.AreEqual(0, calls);
                harness.MainThread.InvokeAsync((Action)(() => calls++)).GetAwaiter().GetResult();
                Assert.AreEqual(1, calls);
            }
        }

        [Test]
        public void Queue_Cancellation_And_Stop_Do_Not_Run_Waiting_Bodies()
        {
            using (var harness = new BackgroundTestHarness(Settings()))
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var cancellation = new CancellationTokenSource())
            {
                var queue = harness.Queue;
                int calls = 0;
                queue.Enqueue("save", () => { entered.Set(); release.Wait(Timeout); });
                try
                {
                    Assert.IsTrue(entered.Wait(Timeout));
                    var cancelled = queue.Enqueue("save", () => { Interlocked.Increment(ref calls); }, cancellationToken: cancellation.Token);
                    cancellation.Cancel();
                    release.Set();
                    Assert.IsTrue(harness.PumpUntil(() => cancelled.IsDone));
                    Assert.IsTrue(cancelled.IsCancelled);
                    Assert.AreEqual(0, calls);
                    harness.Dispose();
                    var refused = queue.Enqueue("save", () => { Interlocked.Increment(ref calls); });
                    Assert.IsTrue(refused.IsCancelled);
                    Assert.AreEqual(0, calls);
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        [Test]
        public void Dispatcher_Uses_The_Delivery_Pump_And_Stops_Without_Calling_Queued_Work()
        {
            using (var harness = new BackgroundTestHarness(Settings()))
            using (var posted = new ManualResetEventSlim())
            {
                var dispatcher = harness.MainThread;
                var owner = Thread.CurrentThread.ManagedThreadId;
                Task<int> result = null;
                var calls = 0;
                harness.Queue.Enqueue("worker", () =>
                {
                    result = dispatcher.InvokeAsync(() => { calls++; return Thread.CurrentThread.ManagedThreadId; });
                    posted.Set();
                });
                Assert.IsTrue(posted.Wait(Timeout));
                Assert.IsFalse(result.IsCompleted);
                Assert.AreEqual(0, calls);
                Assert.IsTrue(harness.PumpUntil(() => result.IsCompleted));
                Assert.AreEqual(owner, result.Result);
                Assert.AreEqual(1, calls);
                posted.Reset();
                harness.Queue.Enqueue("worker", () =>
                {
                    result = dispatcher.InvokeAsync(() => { calls++; return 0; });
                    posted.Set();
                });
                Assert.IsTrue(posted.Wait(Timeout));
                harness.Dispose();
                Assert.IsTrue(result.IsCanceled);
                Assert.AreEqual(1, calls);
            }
        }

        [Test]
        public void Dispatcher_Cancellation_Before_Pump_Skips_Body()
        {
            using (var harness = new BackgroundTestHarness(Settings()))
            using (var posted = new ManualResetEventSlim())
            using (var cancellation = new CancellationTokenSource())
            {
                Task<int> result = null;
                var calls = 0;
                harness.Queue.Enqueue("worker", () =>
                {
                    result = harness.MainThread.InvokeAsync(() => ++calls, cancellation.Token);
                    posted.Set();
                });
                Assert.IsTrue(posted.Wait(Timeout));
                cancellation.Cancel();
                Assert.IsTrue(result.IsCanceled);
                harness.Pump();
                Assert.AreEqual(0, calls);
            }
        }

        [Test]
        public void Shutdown_Cancels_Waiting_Lane_Entries_Even_While_Head_Is_Running()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var harness = new BackgroundTestHarness(new BackgroundSettings
            { workers = 2, mode = BackgroundSettings.ModeBackground, shutdownTimeoutSeconds = 1 }))
            {
                var queue = harness.Queue;
                int calls = 0;
                var first = queue.Enqueue("save", () => { entered.Set(); release.Wait(Timeout); });
                try
                {
                    Assert.IsTrue(entered.Wait(Timeout));
                    var waiting = queue.Enqueue("save", () => { Interlocked.Increment(ref calls); });
                    // Disposing waits for the head, but admission and waiting result cancellation happen first.
                    var watcher = new Thread(() =>
                    {
                        try { SpinWait.SpinUntil(() => waiting.IsCancelled && first.IsCancelled, Timeout); }
                        finally { release.Set(); }
                    }) { IsBackground = true };
                    watcher.Start();
                    try { harness.Dispose(); }
                    finally { release.Set(); watcher.Join(Timeout); }
                    Assert.IsTrue(waiting.IsCancelled);
                    Assert.IsTrue(first.IsCancelled);
                    Assert.AreEqual(0, calls);
                }
                finally { release.Set(); harness.Dispose(); }
            }
        }

        public interface IAdviceProbe
        {
            Pending<string> Save(string value);
            Task<int> OnMain(string key, Task gate);
        }

        [Service]
        public sealed class AdviceProbe : IAdviceProbe
        {
            [Async(Queue = "save")]
            public Pending<string> Save(string value) => Pending.Of(value);

            [SingleFlight(Key = "key")]
            [Synchronized(Key = "key")]
            [MainThread]
            [Transactional(RollbackOnError = true)]
            public Task<int> OnMain(string key, Task gate)
            {
                if (!TransactionSynchronization.IsActive)
                    throw new InvalidOperationException("transaction not open");
                return Finish(gate, Thread.CurrentThread.ManagedThreadId);
            }

            private static async Task<int> Finish(Task gate, int thread)
            {
                await gate.ConfigureAwait(false);
                if (!TransactionSynchronization.IsActive)
                    throw new InvalidOperationException("transaction closed early");
                return thread;
            }
        }

        [Test]
        public void Combined_Advice_Uses_Existing_Queue_And_Opens_Transaction_On_Main_Thread()
        {
            var manager = new AsyncAdviceTests.RecordingManager();
            var context = ApplicationContext.Build(new[]
            {
                typeof(UniSpring.Background.Internal.BackgroundShared), typeof(BackgroundRunner), typeof(AsyncInterceptor), typeof(BackgroundQueue),
                typeof(MainThreadDispatcher), typeof(MainThreadInterceptor), typeof(SynchronizedInterceptor),
                typeof(SingleFlightInterceptor), typeof(TransactionInterceptor), typeof(AdviceProbe)
            }, new ContextOptions { Configure = root =>
            {
                root.RegisterInstance<ITransactionManager>(manager);
                root.RegisterInstance(Settings());
            } });
            using (var posted = new ManualResetEventSlim())
            {
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    var owner = Thread.CurrentThread.ManagedThreadId;
                    var service = context.Get<IAdviceProbe>();
                    var runner = context.Get<BackgroundRunner>();
                    var queue = context.Get<IBackgroundQueue>();
                    Task<int> first = null, second = null;
                    queue.Enqueue("other", () =>
                    {
                        first = service.OnMain("a", gate.Task);
                        second = service.OnMain("a", gate.Task);
                        posted.Set();
                    });
                    Assert.IsTrue(posted.Wait(Timeout));
                    Assert.AreSame(first, second);
                    Assert.AreEqual(0, manager.Begins);
                    runner.Step();
                    Assert.AreEqual(1, manager.Begins);
                    Assert.AreEqual(owner, manager.ExecutionThread);
                    Assert.AreEqual(0, manager.Commits);
                    gate.SetResult(true);
                    Assert.IsTrue(first.Wait(Timeout));
                    Assert.AreEqual(owner, first.Result);
                    Assert.AreEqual(1, manager.Commits);
                    var save = service.Save("record");
                    var barrier = queue.Barrier("save");
                    Assert.IsTrue(SpinWait.SpinUntil(() => barrier.IsDone, Timeout));
                    Assert.IsTrue(save.TryTake(out var value));
                    Assert.AreEqual("record", value);
                }
                finally { gate.TrySetResult(true); context.Dispose(); }
            }
        }
    }
}
