using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace UniSpring.DependencyInjection.Tests
{
    [TestFixture]
    public sealed class ConcurrencyTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
        private static TaskCompletionSource<int> Gate() => new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        [Test]
        public void Locks_Serialize_One_Key_Without_Blocking_Other_Keys()
        {
            using (var locks = new KeyedLock<string>())
            using (var first = locks.AcquireAsync("a").GetAwaiter().GetResult())
            using (var other = locks.AcquireAsync("b").GetAwaiter().GetResult())
            {
                var waiting = locks.AcquireAsync("a");
                Assert.IsFalse(waiting.IsCompleted);
                first.Dispose();
                Assert.IsTrue(waiting.Wait(Timeout));
                using (waiting.Result)
                {
                    first.Dispose(); // an old lease must not release the new one
                    using (var cancellation = new CancellationTokenSource())
                    {
                        var blocked = locks.AcquireAsync("a", cancellation.Token);
                        Assert.IsFalse(blocked.IsCompleted);
                        cancellation.Cancel();
                        Assert.Catch<OperationCanceledException>(() => blocked.GetAwaiter().GetResult());
                    }
                }
            }
        }

        [Test]
        public void Disposing_A_Lock_Cancels_Queued_But_Does_Not_Revoke_The_Lease()
        {
            using (var locks = new AsyncLock())
            using (var held = locks.AcquireAsync().GetAwaiter().GetResult())
            {
                var waiting = locks.AcquireAsync();
                locks.Dispose();
                Assert.Catch<OperationCanceledException>(() => waiting.GetAwaiter().GetResult());
                Assert.Throws<ObjectDisposedException>(() => locks.AcquireAsync().GetAwaiter().GetResult());
            }
        }

        [Test]
        public void Flights_Share_Only_While_Running_And_Fault_Does_Not_Poison_The_Key()
        {
            using (var flights = new SingleFlight<string, int>())
            {
                var gate = Gate();
                var first = flights.Run("a", () => gate.Task);
                var second = flights.Run("a", () => throw new AssertionException("duplicate body"));
                Assert.AreSame(first, second);
                Assert.AreEqual(3, flights.Run("b", () => Task.FromResult(3)).GetAwaiter().GetResult());
                gate.SetException(new InvalidOperationException("failure"));
                Assert.Throws<InvalidOperationException>(() => first.GetAwaiter().GetResult());
                Assert.AreEqual(7, flights.Run("a", () => Task.FromResult(7)).GetAwaiter().GetResult());
            }
        }

        [Test]
        public void Flights_Share_Cancellation_And_Close_Admission()
        {
            using (var flights = new SingleFlight<string, int>())
            using (var cancellation = new CancellationTokenSource())
            {
                var gate = Gate();
                var first = flights.Run("a", () => gate.Task);
                var second = flights.Run("a", () => throw new AssertionException("duplicate body"));
                flights.Dispose();
                Assert.Throws<ObjectDisposedException>(() => flights.Run("b", () => Task.FromResult(1)));
                cancellation.Cancel();
                gate.SetCanceled();
                Assert.Catch<OperationCanceledException>(() => first.GetAwaiter().GetResult());
                Assert.IsTrue(second.IsCanceled);
            }
        }

        [Test]
        public void Flights_Preserve_A_Faulted_OperationCanceledException_And_All_Faults()
        {
            using (var flights = new SingleFlight<string, int>())
            {
                var gate = Gate();
                var first = flights.Run("a", () => gate.Task);
                var second = flights.Run("a", () => throw new AssertionException("duplicate body"));
                var cancelledAsFault = new OperationCanceledException("fault, not cancellation");
                var otherFault = new InvalidOperationException("another fault");
                gate.SetException(new Exception[] { cancelledAsFault, otherFault });

                Assert.Catch<OperationCanceledException>(() => first.GetAwaiter().GetResult());
                Assert.AreSame(first, second);
                Assert.IsTrue(first.IsFaulted);
                Assert.IsFalse(first.IsCanceled);
                CollectionAssert.AreEqual(new Exception[] { cancelledAsFault, otherFault }, first.Exception.InnerExceptions);
                Assert.AreEqual(7, flights.Run("a", () => Task.FromResult(7)).GetAwaiter().GetResult());
            }
        }

        public interface IProbe
        {
            Task<int> Write(string key, Task<int> gate, CancellationToken cancellation = default);
            Task<int> Remove(string key, Task<int> gate);
            Task<int> Read(string key, Task<int> gate);
            Task Plain(Task gate);
        }

        [Service]
        public sealed class Probe : IProbe
        {
            public int Starts;
            [Synchronized(Key = "key")]
            public Task<int> Write(string key, Task<int> gate, CancellationToken cancellation = default)
            { Interlocked.Increment(ref Starts); return gate; }
            [Synchronized(Key = "key")]
            public Task<int> Remove(string key, Task<int> gate)
            { Interlocked.Increment(ref Starts); return gate; }
            [SingleFlight(Key = "key")]
            public Task<int> Read(string key, Task<int> gate) => gate;
            [Synchronized]
            public Task Plain(Task gate) => gate;
        }

        [Test]
        public void Proxy_Serializes_Across_Methods_And_Preserves_Task_Shapes()
        {
            var target = new Probe();
            var syncContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                var sync = new SynchronizedInterceptor();
                var flight = new SingleFlightInterceptor();
                try
                {
                    var service = AopProxies.Create<IProbe>(target, flight, sync);
                    var gate = Gate();
                    var first = service.Write("same", gate.Task);
                    var second = service.Remove("same", Task.FromResult(2));
                    var other = service.Remove("other", Task.FromResult(3));
                    Assert.AreEqual(3, other.GetAwaiter().GetResult());
                    Assert.AreEqual(2, target.Starts);
                    Assert.IsFalse(second.IsCompleted);
                    var plain = service.Plain(gate.Task);
                    Assert.IsFalse(plain.IsCompleted);
                    var read = service.Read("same", gate.Task);
                    Assert.AreSame(read, service.Read("same", Task.FromResult(100)));
                    gate.SetResult(1);
                    Assert.IsTrue(Task.WaitAll(new Task[] { first, second, read, plain }, Timeout));
                    Assert.AreEqual(1, first.Result);
                    Assert.AreEqual(2, second.Result);
                    Assert.AreEqual(1, read.Result);
                    Assert.AreEqual(3, target.Starts);
                }
                finally { sync.Stop(); flight.Stop(); }
            }
            finally { SynchronizationContext.SetSynchronizationContext(syncContext); }
        }

        [Test]
        public void Proxy_Cancellation_While_Waiting_Does_Not_Enter_Body()
        {
            var target = new Probe();
            var sync = new SynchronizedInterceptor();
            var old = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                var service = AopProxies.Create<IProbe>(target, sync);
                var gate = Gate();
                var first = service.Write("same", gate.Task);
                try
                {
                    using (var cancellation = new CancellationTokenSource())
                    {
                        var second = service.Write("same", Task.FromResult(2), cancellation.Token);
                        cancellation.Cancel();
                        Assert.Catch<OperationCanceledException>(() => second.GetAwaiter().GetResult());
                        Assert.AreEqual(1, target.Starts);
                    }
                }
                finally { gate.TrySetResult(1); first.GetAwaiter().GetResult(); }
            }
            finally { sync.Stop(); SynchronizationContext.SetSynchronizationContext(old); }
        }

        public sealed class InvalidProbe
        {
            [Synchronized(Key = "missing")]
            public Task BadKey() => Task.CompletedTask;
            [SingleFlight]
            public int BadReturn() => 0;
        }

        [Test]
        public void Unsupported_Advice_Is_Refused_At_Planning()
        {
            var sync = new SynchronizedInterceptor();
            try
            {
                Assert.Throws<ArgumentException>(() => sync.Matches(typeof(InvalidProbe).GetMethod("BadKey")));
                Assert.Throws<NotSupportedException>(() => new SingleFlightInterceptor().Matches(typeof(InvalidProbe).GetMethod("BadReturn")));
            }
            finally { sync.Stop(); }
        }

        [Test]
        public void Latest_Request_Invalidates_And_Cancels_Previous_Without_Cancelling_The_New_One()
        {
            using (var lifetime = new AsyncScope())
            using (var latest = new LatestOperation(lifetime.Token))
            using (var first = latest.Begin())
            using (var second = latest.Begin())
            {
                Assert.IsFalse(first.IsCurrent);
                Assert.IsTrue(first.Token.IsCancellationRequested);
                first.Dispose();
                Assert.IsTrue(second.IsCurrent);
                lifetime.Dispose();
                Assert.IsFalse(second.IsCurrent);
                Assert.IsTrue(second.Token.IsCancellationRequested);
                Assert.Catch<OperationCanceledException>(() => latest.Begin());
            }
        }

        [Test]
        public void Latest_Request_Can_Be_Disposed_From_Its_Cancellation_Callback()
        {
            using (var latest = new LatestOperation())
            using (var first = latest.Begin())
            using (first.Token.Register(first.Dispose))
            using (var next = latest.Begin())
            {
                Assert.IsTrue(next.IsCurrent);
                latest.Invalidate();
                Assert.IsFalse(next.IsCurrent);
                Assert.IsTrue(next.Token.IsCancellationRequested);
            }
        }

        [Test]
        public void Keyed_Subscriptions_Are_Ordered_Isolated_And_Removable_During_Delivery()
        {
            var seen = new List<int>();
            using (var routes = new KeyedSubscriptions<string, int>())
            using (var scope = new SubscriptionScope())
            {
                IDisposable first = null;
                first = scope.Add(routes.Subscribe("a", value => { seen.Add(value); first.Dispose(); }));
                scope.Add(routes.Subscribe("a", _ => throw new InvalidOperationException("listener failed")));
                scope.Add(routes.Subscribe("a", value => seen.Add(value * 10)));
                scope.Add(routes.Subscribe("b", _ => Assert.Fail("wrong key")));
                LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("listener failed"));
                routes.Publish("a", 2);
                LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("listener failed"));
                routes.Publish("a", 3);
                CollectionAssert.AreEqual(new[] { 2, 20, 30 }, seen);
                scope.Dispose();
                routes.Publish("a", 4);
                CollectionAssert.AreEqual(new[] { 2, 20, 30 }, seen);
            }
        }
    }
}
