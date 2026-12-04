using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace UniSpring.DependencyInjection.Tests
{
    public sealed class ExecutionReliabilityTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
        private static TaskCompletionSource<int> Gate() => new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        private static void Complete(Task task) => Assert.IsTrue(SpinWait.SpinUntil(() => task.IsCompleted, Deadline), "task never completed");

        public interface IProbe
        {
            Task Plain(Task body);
            Task<int> Typed(string a, string b, Task<int> body);
            Task<int> Read(string a, string b, Task<int> body, CancellationToken cancellation);
            Task Recursive(Func<Task> work);
            Task<int> Lifetime(TaskCompletionSource<int> body, CancellationToken cancellation);
        }
        public sealed class Probe : IProbe
        {
            public int Starts;
            public CancellationToken Producer;
            [SingleFlight]
            [Synchronized]
            public Task Plain(Task body) => body;
            [Synchronized(Keys = new[] { "a", "b" }, TimeoutMilliseconds = 2000)]
            public Task<int> Typed(string a, string b, Task<int> body) { Starts++; return body; }
            [SingleFlight(Keys = new[] { "a", "b" })]
            public Task<int> Read(string a, string b, Task<int> body, CancellationToken cancellation)
            { Producer = cancellation; Starts++; return body; }
            [Synchronized]
            public Task Recursive(Func<Task> work) => work();
            [SingleFlight]
            public async Task<int> Lifetime(TaskCompletionSource<int> body, CancellationToken cancellation)
            {
                using (cancellation.Register(() => body.TrySetCanceled(cancellation)))
                    return await body.Task.ConfigureAwait(false);
            }
        }

        [Test]
        public void Plain_Task_Through_Combined_Advice_Preserves_Faulted_OCE_And_All_Exceptions()
        {
            var sync = new SynchronizedInterceptor();
            var flight = new SingleFlightInterceptor();
            try
            {
                var service = AopProxies.Create<IProbe>(new Probe(), flight, sync);
                var gate = Gate();
                var one = service.Plain(gate.Task);
                var two = service.Plain(gate.Task);
                Assert.AreSame(one, two);
                var errors = new Exception[] { new OperationCanceledException("fault"), new ArgumentException("second") };
                gate.SetException(errors);
                Complete(one);
                Assert.IsTrue(one.IsFaulted);
                Assert.IsFalse(one.IsCanceled);
                CollectionAssert.AreEqual(errors, one.Exception.InnerExceptions);
                Complete(service.Plain(Task.CompletedTask));
            }
            finally { sync.Stop(); flight.Stop(); }
        }

        [Test]
        public void Composite_Lock_Keys_Serialize_Equal_Tuples_Only()
        {
            var old = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            var sync = new SynchronizedInterceptor();
            var gate = Gate();
            Task<int> one = null, two = null;
            try
            {
                var target = new Probe();
                var service = AopProxies.Create<IProbe>(target, sync);
                one = service.Typed("a", "b", gate.Task);
                two = service.Typed("a", "b", Task.FromResult(2));
                Assert.AreEqual(3, service.Typed("a", "c", Task.FromResult(3)).GetAwaiter().GetResult());
                Assert.IsFalse(two.IsCompleted);
                Assert.AreEqual(2, target.Starts);
                gate.SetResult(1);
                Complete(two);
                Assert.AreEqual(2, two.Result);
                Assert.AreEqual(3, target.Starts);
            }
            finally
            {
                gate.TrySetResult(1);
                if (one != null) SpinWait.SpinUntil(() => one.IsCompleted, Deadline);
                if (two != null) SpinWait.SpinUntil(() => two.IsCompleted, Deadline);
                sync.Stop(); SynchronizationContext.SetSynchronizationContext(old);
            }
        }

        [Test]
        public void First_Waiter_Cancellation_Does_Not_Cancel_Shared_Producer_Or_Other_Waiters()
        {
            var flight = new SingleFlightInterceptor();
            var gate = Gate();
            using (var firstToken = new CancellationTokenSource())
            using (var secondToken = new CancellationTokenSource())
            {
                try
                {
                    var target = new Probe();
                    var service = AopProxies.Create<IProbe>(target, flight);
                    var first = service.Read("a", "b", gate.Task, firstToken.Token);
                    var second = service.Read("a", "b", gate.Task, secondToken.Token);
                    var independent = service.Read("a", "c", Task.FromResult(7), default);
                    Complete(independent);
                    Assert.AreEqual(7, independent.Result);
                    Assert.AreEqual(2, target.Starts);
                    firstToken.Cancel();
                    Complete(first);
                    Assert.IsTrue(first.IsCanceled);
                    Assert.IsFalse(target.Producer.IsCancellationRequested);
                    Assert.IsFalse(second.IsCompleted);
                    gate.SetResult(42);
                    Complete(second);
                    Assert.AreEqual(42, second.Result);
                }
                finally { gate.TrySetResult(42); flight.Stop(); }
            }
        }

        [Test]
        public void Stop_Cancels_The_Producer_Lifetime_And_Closes_Admission()
        {
            var flight = new SingleFlightInterceptor();
            var gate = Gate();
            try
            {
                var service = AopProxies.Create<IProbe>(new Probe(), flight);
                var running = service.Lifetime(gate, default);
                flight.Stop();
                Complete(running);
                Assert.IsTrue(running.IsCanceled);
                Assert.Throws<ObjectDisposedException>(() => service.Lifetime(gate, default));
            }
            finally { gate.TrySetResult(1); flight.Stop(); }
        }

        [Test]
        public void Same_Flow_Reacquisition_Is_Rejected_Instead_Of_Hanging()
        {
            var sync = new SynchronizedInterceptor();
            try
            {
                var service = AopProxies.Create<IProbe>(new Probe(), sync);
                var task = service.Recursive(() => service.Recursive(() => Task.CompletedTask));
                Complete(task);
                Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
                Complete(service.Recursive(() => Task.CompletedTask));
            }
            finally { sync.Stop(); }
        }

        [Test]
        public void Recursive_SingleFlight_Fails_And_Does_Not_Poison_Key()
        {
            using (var flights = new SingleFlight<string, int>())
            {
                var task = flights.Run("a", () => flights.Run("a", () => Task.FromResult(1)));
                Complete(task);
                Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
                Assert.AreEqual(2, flights.Run("a", () => Task.FromResult(2)).GetAwaiter().GetResult());
            }
        }

        [Test]
        public void Timeout_And_Cancellation_Remove_Waiters_From_Diagnostics()
        {
            using (var locks = new KeyedLock<string>())
            using (var first = locks.AcquireAsync("a").GetAwaiter().GetResult())
            using (var cancel = new CancellationTokenSource())
            {
                var waiter = locks.AcquireAsync("a", cancel.Token);
                var held = locks.Snapshot()[0];
                Assert.IsTrue(held.Held);
                Assert.AreEqual(1, held.Waiting);
                var timed = locks.AcquireAsync("a", timeoutMilliseconds: 0);
                Complete(timed);
                Assert.Throws<TimeoutException>(() => timed.GetAwaiter().GetResult());
                Assert.AreEqual(1, locks.Snapshot()[0].Waiting);
                cancel.Cancel();
                Complete(waiter);
                Assert.IsTrue(waiter.IsCanceled);
                Assert.AreEqual(0, locks.Snapshot()[0].Waiting);
                first.Dispose();
                Assert.IsEmpty(locks.Snapshot());
            }
        }

        [Test]
        public void Partial_Keys_Are_Diagnosed_And_Invalid_Keys_Rejected()
        {
            var method = typeof(Probe).GetMethod(nameof(Probe.Read));
            StringAssert.Contains("ignores argument", ArgumentKey.PartialKeyWarning(method, null, new[] { "a", "b" }));
            Assert.Throws<ArgumentException>(() => new ArgumentKey(method, null, new[] { "a", "a" }));
            Assert.Throws<ArgumentException>(() => new ArgumentKey(method, "cancellation"));
            Assert.Throws<ArgumentException>(() => new ArgumentKey(method, "a", new[] { "b" }));
        }
    }
}
