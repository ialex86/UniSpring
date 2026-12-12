using System;
using System.Collections.Generic;
using System.Threading;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using UniSpring.Background;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using UniSpring.DependencyInjection.Editor;
using UnityEngine;
using UnityEngine.TestTools;

namespace UniSpring.Caching.Tests
{
    [TestFixture]
    public sealed class CachingTests
    {
        public sealed class Shape
        {
            public int Value;
        }

        public sealed class Counter
        {
            public int Calls;
            public IShapes Self;
            public readonly TaskCompletionSource<bool> Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim(true);
        }

        public interface IShapes
        {
            Shape Get(int id, CancellationToken token = default);
            Shape Nothing(int id);
            Shape Broken(int id);
            Task<Shape> Load(int id);
            Task<Shape> FailLoad(int id);
            Pending<Shape> Build(int id, string tag);
            Pending<Shape> BuildShared(int id);
            void Forget(int id);
            Pending<Shape> Rebuild(int id);
            void ForgetAll();
            void FailAfterForgetting(int id);
            Task<int> Tally(int id);
            Task<int> CountFailing(int id);
            int Slow(int id);
            int Again(int id);
            void ForgetBuilds();
        }

        [Service]
        public sealed class Shapes : IShapes
        {
            private readonly Counter m_Counter;
            public Shapes(Counter counter) { m_Counter = counter; }

            [Cacheable("shapes")]
            public Shape Get(int id, CancellationToken token = default) => Count(id);

            [Cacheable("shapes")]
            public Shape Nothing(int id)
            {
                Interlocked.Increment(ref m_Counter.Calls);
                return null;
            }

            [Cacheable("shapes")]
            public Shape Broken(int id)
            {
                Interlocked.Increment(ref m_Counter.Calls);
                throw new InvalidOperationException("broken");
            }

            [Cacheable("loads")]
            public Task<Shape> Load(int id) => Task.FromResult(Count(id));

            [Cacheable("loads")]
            public Task<Shape> FailLoad(int id)
            {
                Interlocked.Increment(ref m_Counter.Calls);
                return Task.FromException<Shape>(new InvalidOperationException("load failed"));
            }

            [Cacheable("builds", Key = "id")]
            [Async]
            public Pending<Shape> Build(int id, string tag)
            {
                m_Counter.Entered.Set();
                m_Counter.Release.Wait(5000);
                return Pending.Of(Count(id));
            }

            [Cacheable("builds", Sync = true)]
            [Async]
            public Pending<Shape> BuildShared(int id)
            {
                m_Counter.Entered.Set();
                m_Counter.Release.Wait(5000);
                return Pending.Of(Count(id));
            }

            [CacheEvict("shapes", Key = "id")]
            public void Forget(int id) { }

            [CacheEvict("builds")]
            [Async]
            public Pending<Shape> Rebuild(int id) => Pending.Of(new Shape { Value = -id });

            [CacheEvict("shapes", AllEntries = true)]
            public void ForgetAll() { }

            [CacheEvict("shapes", Key = "id", BeforeInvocation = true)]
            public void FailAfterForgetting(int id) => throw new InvalidOperationException("after evict");

            [Cacheable("counts", Sync = true)]
            public Task<int> Tally(int id) => m_Counter.Gate.Task.ContinueWith(_ => { Interlocked.Increment(ref m_Counter.Calls); return id * 10; });

            [Cacheable("counts", Sync = true)]
            public Task<int> CountFailing(int id) => m_Counter.Gate.Task.ContinueWith<int>(_ =>
            {
                Interlocked.Increment(ref m_Counter.Calls);
                throw new InvalidOperationException("count failed");
            });

            [Cacheable("slow", Sync = true)]
            public int Slow(int id)
            {
                Interlocked.Increment(ref m_Counter.Calls);
                m_Counter.Entered.Set();
                m_Counter.Release.Wait(5000);
                return id;
            }

            [Cacheable("slow", Sync = true)]
            public int Again(int id) => m_Counter.Self.Again(id);

            [CacheEvict("builds", AllEntries = true)]
            public void ForgetBuilds() { }

            private Shape Count(int id)
            {
                Interlocked.Increment(ref m_Counter.Calls);
                return new Shape { Value = id };
            }
        }

        [Component]
        public sealed class SmallCache : MemoryCache
        {
            public readonly List<object> Removed = new List<object>();
            public SmallCache() : base("shapes", 2) { }
            protected override void OnRemoved(object key, object value) { lock (Removed) Removed.Add(key); }
        }

        public interface IVoidCacheable { void Touch(); }

        [Service]
        public sealed class VoidCacheable : IVoidCacheable
        {
            [Cacheable("bad")]
            public void Touch() { }
        }

        public interface ITokenSync { Shape Get(int id, CancellationToken token); }

        [Service]
        public sealed class TokenSync : ITokenSync
        {
            [Cacheable("bad", Sync = true)]
            public Shape Get(int id, CancellationToken token) => new Shape();
        }

        public interface IValueTaskCacheable { ValueTask<Shape> Get(int id); }

        [Service]
        public sealed class ValueTaskCacheable : IValueTaskCacheable
        {
            [Cacheable("bad")]
            public ValueTask<Shape> Get(int id) => new ValueTask<Shape>(new Shape());
        }

        [Component]
        public sealed class OtherSmallCache : MemoryCache
        {
            public OtherSmallCache() : base("shapes", 4) { }
        }

        private static readonly Type[] Infrastructure =
        {
            typeof(BackgroundShared), typeof(BackgroundRunner), typeof(AsyncInterceptor),
            typeof(CacheManager), typeof(CacheFlights), typeof(CacheableInterceptor), typeof(CacheEvictInterceptor)
        };

        private static ApplicationContext Build(Counter counter, string mode, params Type[] beans)
        {
            var types = new List<Type>(Infrastructure);
            types.AddRange(beans);
            return ApplicationContext.Build(types.ToArray(), new ContextOptions
            {
                Configure = root =>
                {
                    root.RegisterInstance(counter);
                    root.RegisterInstance(new BackgroundSettings { mode = mode, workers = 2 });
                }
            });
        }

        private static void Pump(ApplicationContext context, Func<bool> done)
        {
            var runner = context.Get<BackgroundRunner>();
            for (var attempt = 0; attempt < 5000 && !done(); attempt++)
            {
                runner.Step();
                Thread.Sleep(1);
            }
            Assert.IsTrue(done(), "the background work did not end in time");
        }

        [Test]
        public void Memory_Cache_Drops_The_Least_Recently_Used_Entry()
        {
            var cache = new SmallCache();
            object one = 1;
            cache.Put("a", one);
            cache.Put("b", 2);
            object value;
            Assert.IsTrue(cache.TryGet("a", out value));
            cache.Put("c", 3);
            Assert.IsFalse(cache.TryGet("b", out value));
            Assert.IsTrue(cache.TryGet("a", out value));
            Assert.AreEqual(1, value);
            Assert.AreEqual(2, cache.Count);
            CollectionAssert.AreEqual(new object[] { "b" }, cache.Removed);
            cache.Put("a", one);
            CollectionAssert.AreEqual(new object[] { "b" }, cache.Removed, "the same value again is no removal");
            cache.Clear();
            Assert.AreEqual(0, cache.Count);
            Assert.Throws<ArgumentNullException>(() => cache.Put("x", null));
        }

        [Test]
        public void A_Plain_Result_Is_Stored_By_Its_Arguments_And_Evicted()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(Shapes), typeof(SmallCache)))
            {
                var shapes = context.Get<IShapes>();
                var first = shapes.Get(1);
                Assert.AreSame(first, shapes.Get(1, new CancellationTokenSource().Token), "the token is no part of the key");
                Assert.AreEqual(1, counter.Calls);
                Assert.AreEqual(2, shapes.Get(2).Value);
                Assert.AreEqual(2, counter.Calls);

                shapes.Forget(1);
                Assert.AreNotSame(first, shapes.Get(1));
                Assert.AreEqual(3, counter.Calls);

                shapes.ForgetAll();
                shapes.Get(2);
                Assert.AreEqual(4, counter.Calls);

                Assert.Throws<InvalidOperationException>(() => shapes.FailAfterForgetting(2));
                shapes.Get(2);
                Assert.AreEqual(5, counter.Calls, "BeforeInvocation evicts even when the method fails");

                Assert.AreSame(context.Get<SmallCache>(), context.Get<ICacheManager>().GetCache("shapes"));
            }
        }

        [Test]
        public void Null_Results_And_Failures_Are_Not_Stored()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(Shapes)))
            {
                var shapes = context.Get<IShapes>();
                Assert.IsNull(shapes.Nothing(7));
                Assert.IsNull(shapes.Nothing(7));
                Assert.AreEqual(2, counter.Calls);
                Assert.Throws<InvalidOperationException>(() => shapes.Broken(8));
                Assert.Throws<InvalidOperationException>(() => shapes.Broken(8));
                Assert.AreEqual(4, counter.Calls);
            }
        }

        [Test]
        public void A_Task_Result_Is_Stored_When_It_Succeeds()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(Shapes)))
            {
                var shapes = context.Get<IShapes>();
                var first = shapes.Load(3).GetAwaiter().GetResult();
                var second = shapes.Load(3);
                Assert.IsTrue(second.IsCompleted);
                Assert.AreSame(first, second.Result);
                Assert.AreEqual(1, counter.Calls);

                Assert.Throws<InvalidOperationException>(() => shapes.FailLoad(4).GetAwaiter().GetResult());
                Assert.Throws<InvalidOperationException>(() => shapes.FailLoad(4).GetAwaiter().GetResult());
                Assert.AreEqual(3, counter.Calls);
            }
        }

        [TestCase(BackgroundSettings.ModeInline)]
        [TestCase(BackgroundSettings.ModeBackground)]
        public void A_Pending_Result_Is_Stored_And_A_Hit_Queues_No_Work(string mode)
        {
            var counter = new Counter();
            using (var context = Build(counter, mode, typeof(Shapes)))
            {
                var shapes = context.Get<IShapes>();
                Shape first = null;
                shapes.Build(5, "a").Then(shape => first = shape);
                Pump(context, () => first != null);

                var mainThread = Thread.CurrentThread.ManagedThreadId;
                var thread = 0;
                Shape second = null;
                var hit = shapes.Build(5, "other tag is no part of the key");
                Assert.IsTrue(hit.IsDone, "a hit is there at once");
                hit.Then(shape =>
                {
                    second = shape;
                    thread = Thread.CurrentThread.ManagedThreadId;
                });
                Assert.IsNull(second, "a hit is delivered by the scheduler, not inside Then");
                Pump(context, () => second != null);
                Assert.AreSame(first, second);
                Assert.AreEqual(mainThread, thread);
                Assert.AreEqual(1, counter.Calls);

                Shape rebuilt = null;
                shapes.Rebuild(5).Then(shape => rebuilt = shape);
                Pump(context, () => rebuilt != null);
                Shape third = null;
                shapes.Build(5, "a").Then(shape => third = shape);
                Pump(context, () => third != null);
                Assert.AreNotSame(first, third, "the eviction ran when Rebuild ended");
                Assert.AreEqual(2, counter.Calls);
            }
        }

        [Test]
        public void A_Discarded_Pending_Result_Is_Not_Stored()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeBackground, typeof(Shapes)))
            {
                counter.Release.Reset();
                var shapes = context.Get<IShapes>();
                var discarded = shapes.Build(6, "a");
                Assert.IsTrue(counter.Entered.Wait(5000));
                discarded.Discard();
                counter.Release.Set();
                Shape next = null;
                shapes.Build(6, "a").Then(shape => next = shape);
                Pump(context, () => next != null);
                Assert.AreEqual(2, counter.Calls);
            }
        }

        [Test]
        public void Sync_Shares_One_Run_Between_Callers_And_One_Discard_Leaves_The_Others()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeBackground, typeof(Shapes)))
            {
                counter.Release.Reset();
                var shapes = context.Get<IShapes>();
                var first = shapes.BuildShared(9);
                Assert.IsTrue(counter.Entered.Wait(5000));
                var second = shapes.BuildShared(9);
                Assert.AreNotSame(first, second);
                first.Discard();
                Shape value = null;
                second.Then(shape => value = shape);
                counter.Release.Set();
                Pump(context, () => value != null);
                Assert.AreEqual(1, counter.Calls);
                Assert.AreEqual(9, value.Value);
                Assert.IsTrue(shapes.BuildShared(9).IsDone, "the shared run was stored");
                Assert.AreEqual(0, context.Get<CacheFlights>().Running, "the finished flight left");
                Assert.AreEqual(1, counter.Calls);
            }
        }

        [Test]
        public void An_Eviction_During_A_Shared_Run_Ends_The_Sharing_And_Keeps_Its_Result_Out()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeBackground, typeof(Shapes)))
            {
                counter.Release.Reset();
                var shapes = context.Get<IShapes>();
                Shape before = null;
                shapes.BuildShared(4).Then(shape => before = shape);
                Assert.IsTrue(counter.Entered.Wait(5000));
                shapes.ForgetBuilds();
                Shape after = null;
                shapes.BuildShared(4).Then(shape => after = shape);
                counter.Release.Set();
                Pump(context, () => before != null && after != null);
                Assert.AreNotSame(before, after);
                Assert.AreEqual(2, counter.Calls, "the call after the eviction did not join the old run");
                Shape third = null;
                shapes.BuildShared(4).Then(shape => third = shape);
                Pump(context, () => third != null);
                Assert.AreSame(after, third, "only the run started after the eviction was stored");
                Assert.AreEqual(2, counter.Calls);
            }
        }

        [Test]
        public void Sync_Tasks_Share_A_Value_Type_Result_And_A_Failure_Is_Not_Stored()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(Shapes)))
            {
                var shapes = context.Get<IShapes>();
                var first = shapes.Tally(3);
                var second = shapes.Tally(3);
                Assert.AreSame(first, second);
                var failing = shapes.CountFailing(4);
                var failingToo = shapes.CountFailing(4);
                Assert.AreSame(failing, failingToo);
                counter.Gate.SetResult(true);
                Assert.AreEqual(30, first.GetAwaiter().GetResult());
                Assert.Throws<InvalidOperationException>(() => failing.GetAwaiter().GetResult());
                Assert.AreEqual(2, counter.Calls);
                Assert.IsTrue(SpinWait.SpinUntil(() => context.Get<CacheFlights>().Running == 0, 5000), "the ended runs left");
                Assert.AreEqual(30, shapes.Tally(3).Result);
                Assert.Throws<InvalidOperationException>(() => shapes.CountFailing(4).GetAwaiter().GetResult());
                Assert.AreEqual(3, counter.Calls, "the failure was not stored");
            }
        }

        [Test]
        public void Sync_Plain_Calls_Of_One_Key_Run_Once_And_A_Call_Back_To_Itself_Throws()
        {
            var counter = new Counter();
            using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(Shapes)))
            {
                var shapes = context.Get<IShapes>();
                counter.Release.Reset();
                var other = Task.Factory.StartNew(() => shapes.Slow(1), TaskCreationOptions.LongRunning);
                Assert.IsTrue(counter.Entered.Wait(5000));
                var waiting = Task.Factory.StartNew(() => shapes.Slow(1), TaskCreationOptions.LongRunning);
                Assert.AreEqual(2, shapes.Slow(2), "another key does not wait");
                counter.Release.Set();
                Assert.AreEqual(1, other.Result);
                Assert.AreEqual(1, waiting.Result);
                Assert.AreEqual(2, counter.Calls);

                counter.Self = shapes;
                Assert.Throws<InvalidOperationException>(() => shapes.Again(9));
            }
        }

        [Test]
        public void End_Hooks_Run_Each_On_Its_Own()
        {
            var pending = new Pending<Shape>(null);
            var heard = 0;
            pending.WhenEnded((value, ok) => throw new InvalidOperationException("hook"));
            pending.WhenEnded((value, ok) => heard += ok ? 1 : 0);
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: hook"));
            pending.Complete(new Shape());
            Assert.AreEqual(1, heard);
            pending.WhenEnded((value, ok) => heard += ok ? 10 : 0);
            Assert.AreEqual(11, heard, "a hook added after the end runs at once");
        }

        [Test]
        public void Cacheable_Without_A_Result_And_Duplicate_Cache_Names_Are_Refused()
        {
            var counter = new Counter();
            var refused = Assert.Catch<Exception>(() =>
            {
                using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(VoidCacheable)))
                    context.Get<IVoidCacheable>();
            });
            StringAssert.Contains("needs a result", Flatten(refused));
            var duplicate = Assert.Catch<Exception>(() =>
            {
                using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(SmallCache), typeof(OtherSmallCache)))
                    context.Get<ICacheManager>();
            });
            StringAssert.Contains("two cache beans", Flatten(duplicate));
            var token = Assert.Catch<Exception>(() =>
            {
                using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(TokenSync)))
                    context.Get<ITokenSync>();
            });
            StringAssert.Contains("CancellationToken", Flatten(token));
            var valueTask = Assert.Catch<Exception>(() =>
            {
                using (var context = Build(counter, BackgroundSettings.ModeInline, typeof(ValueTaskCacheable)))
                    context.Get<IValueTaskCacheable>();
            });
            StringAssert.Contains("ends after the call returns", Flatten(valueTask));
        }

        [Test]
        public void Cached_Task_And_Pending_Results_Get_Aot_Hints()
        {
            var hints = ProxyGenerator.AotTypes(typeof(CachingTests).Assembly);
            CollectionAssert.Contains(hints, typeof(CacheTaskAotHint<Shape>));
            CollectionAssert.Contains(hints, typeof(CachePendingAotHint<Shape>));
            var source = ProxySourceWriter.Write("Game", new Type[0], hints, ProxySourceWriter.PlayerGuard);
            StringAssert.Contains("new global::UniSpring.Caching.CachePendingAotHint<global::UniSpring.Caching.Tests.CachingTests.Shape>(null);", source);
        }

        private static string Flatten(Exception exception)
        {
            var text = "";
            for (var current = exception; current != null; current = current.InnerException)
                text += current.Message + "\n";
            return text;
        }
    }
}
