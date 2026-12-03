using System;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using UniSpring.Transactions;

namespace UniSpring.Background.Tests
{
    [TestFixture]
    public sealed class AsyncAdviceTests
    {
        public sealed class Result { public int Value; }

        public sealed class AdviceGate : IDisposable
        {
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Continue = new ManualResetEventSlim(true);
            public void Dispose() { Continue.Set(); Entered.Dispose(); Continue.Dispose(); }
        }

        public interface IInner { void Touch(); }

        [Service]
        public sealed class Inner : IInner
        {
            private readonly RecordingManager m_Manager;
            public Inner(ITransactionManager manager) => m_Manager = (RecordingManager)manager;

            [Transactional]
            public void Touch()
            {
                if (!m_Manager.Active)
                    throw new InvalidOperationException("nested transaction not active");
                Interlocked.Increment(ref m_Manager.Touches);
            }
        }

        public interface IOuter { Pending<Result> Make(bool fail); }

        [Service]
        public sealed class Outer : IOuter
        {
            private readonly IInner m_Inner;
            private readonly RecordingManager m_Manager;
            private readonly AdviceGate m_Gate;
            public Outer(IInner inner, ITransactionManager manager, AdviceGate gate)
            {
                m_Inner = inner;
                m_Manager = (RecordingManager)manager;
                m_Gate = gate;
            }

            [Async]
            [Transactional(RollbackOnError = true)]
            public Pending<Result> Make(bool fail)
            {
                if (!m_Manager.Active)
                    throw new InvalidOperationException("outer transaction not active");
                m_Gate.Entered.Set();
                m_Gate.Continue.Wait();
                m_Inner.Touch();
                if (fail)
                    throw new InvalidOperationException("expected advice failure");
                return Pending.Of(new Result { Value = 42 });
            }
        }

        public sealed class RecordingManager : ITransactionManager
        {
            private readonly AsyncLocal<bool> m_Active = new AsyncLocal<bool>();
            public int Begins;
            public int Commits;
            public int Rollbacks;
            public int Touches;
            public int ExecutionThread;
            public bool Active => m_Active.Value;

            public ITransaction Begin()
            {
                Interlocked.Increment(ref Begins);
                if (m_Active.Value)
                    return new Scope(this, false);
                ExecutionThread = Thread.CurrentThread.ManagedThreadId;
                m_Active.Value = true;
                return new Scope(this, true);
            }

            private sealed class Scope : ITransaction
            {
                private readonly RecordingManager m_Owner;
                private readonly bool m_Root;
                public Scope(RecordingManager owner, bool root) { m_Owner = owner; m_Root = root; }
                public void Commit() { if (m_Root) Interlocked.Increment(ref m_Owner.Commits); }
                public void Rollback() { if (m_Root) Interlocked.Increment(ref m_Owner.Rollbacks); }
                public void Dispose() { if (m_Root) m_Owner.m_Active.Value = false; }
            }
        }

        [Component]
        [UniSpring.DependencyInjection.Order(-20000)]
        public sealed class EarlyScope : ScopeInterceptor
        {
            protected override bool Applies(MethodInfo method) => method.DeclaringType == typeof(Outer) && method.Name == "Make";
            protected override IDisposable Open(IMethodInvocation invocation) => new EmptyScope();
            private sealed class EmptyScope : IDisposable { public void Dispose() { } }
        }

        [Test]
        public void Earlier_Custom_Scope_Is_Rejected_Before_Any_Async_Body_Runs()
        {
            var manager = new RecordingManager();
            using (var gate = new AdviceGate())
            {
                var failure = Assert.Throws<NotSupportedException>(() => ApplicationContext.Build(new[]
                {
                    typeof(BackgroundShared), typeof(BackgroundRunner), typeof(AsyncInterceptor),
                    typeof(TransactionInterceptor), typeof(EarlyScope), typeof(Inner), typeof(Outer)
                }, new ContextOptions { Configure = root =>
                {
                    root.RegisterInstance<ITransactionManager>(manager);
                    root.RegisterInstance(gate);
                    root.RegisterInstance(new BackgroundSettings { mode = BackgroundSettings.ModeInline });
                } }));
                StringAssert.Contains("must run before scope/transaction advice", failure.Message);
                Assert.AreEqual(0, manager.Begins);
            }
        }

        [TestCase(BackgroundSettings.ModeInline)]
        [TestCase(BackgroundSettings.ModeBackground)]
        public void Async_Is_Outer_To_Transaction_And_Nested_Scope_Covers_Body(string mode)
        {
            var manager = new RecordingManager();
            using (var gate = new AdviceGate())
            {
            var context = ApplicationContext.Build(new[]
            {
                typeof(BackgroundShared), typeof(BackgroundRunner), typeof(AsyncInterceptor),
                typeof(TransactionInterceptor), typeof(Inner), typeof(Outer)
            }, new ContextOptions { Configure = root =>
            {
                root.RegisterInstance<ITransactionManager>(manager);
                root.RegisterInstance(gate);
                root.RegisterInstance(new BackgroundSettings { mode = mode, workers = 2 });
            } });
            try
            {
                var service = context.Get<IOuter>();
                var mainThread = Thread.CurrentThread.ManagedThreadId;
                int thenThread = 0, catchThread = 0;
                Result value = null;
                Exception failure = null;
                var success = service.Make(false).Then(result =>
                {
                    value = result;
                    thenThread = Thread.CurrentThread.ManagedThreadId;
                });
                var broken = service.Make(true).Catch(exception =>
                {
                    failure = exception;
                    catchThread = Thread.CurrentThread.ManagedThreadId;
                });
                var runner = context.Get<BackgroundRunner>();
                for (var attempt = 0; attempt < 5000 && (value == null || failure == null); attempt++)
                {
                    runner.Step();
                    Thread.Sleep(1);
                }
                Assert.IsTrue(success.IsDone);
                Assert.IsTrue(broken.IsDone);
                Assert.AreEqual(42, value?.Value);
                Assert.AreEqual("expected advice failure", failure?.Message);
                Assert.AreEqual(mainThread, thenThread);
                Assert.AreEqual(mainThread, catchThread);
                Assert.AreEqual(mode == BackgroundSettings.ModeInline, manager.ExecutionThread == mainThread);
                Assert.AreEqual(4, manager.Begins, "both nested calls join their outer boundary");
                Assert.AreEqual(1, manager.Commits);
                Assert.AreEqual(1, manager.Rollbacks);
                Assert.AreEqual(2, manager.Touches);
                Assert.IsFalse(manager.Active);
            }
            finally { context.Dispose(); }
            }
        }

        [Test]
        public void Stopping_A_Running_Transactional_Async_Cancels_Delivery_But_Lets_The_Boundary_Finish()
        {
            var manager = new RecordingManager();
            using (var gate = new AdviceGate())
            {
                gate.Continue.Reset();
                var context = ApplicationContext.Build(new[]
                {
                    typeof(BackgroundShared), typeof(BackgroundRunner), typeof(AsyncInterceptor),
                    typeof(TransactionInterceptor), typeof(Inner), typeof(Outer)
                }, new ContextOptions { Configure = root =>
                {
                    root.RegisterInstance<ITransactionManager>(manager);
                    root.RegisterInstance(gate);
                    root.RegisterInstance(new BackgroundSettings
                    {
                        mode = BackgroundSettings.ModeBackground, workers = 1, shutdownTimeoutSeconds = 0f
                    });
                } });
                try
                {
                    var pool = context.Get<BackgroundRunner>().Scheduler.Pool;
                    var callback = 0;
                    var pending = context.Get<IOuter>().Make(false).Then(_ => callback++).Catch(_ => callback++);
                    Assert.IsTrue(gate.Entered.Wait(5000), "transactional body began on the pool");
                    context.Dispose();
                    Assert.IsTrue(pending.IsCancelled);
                    gate.Continue.Set();
                    for (var tries = 0; tries < 5000 && pool.Threads > 0; tries++)
                        Thread.Sleep(1);
                    Assert.AreEqual(0, pool.Threads);
                    Assert.AreEqual(0, callback);
                    Assert.AreEqual(1, manager.Commits, "already admitted work finishes its boundary");
                }
                finally
                {
                    gate.Continue.Set();
                    context.Dispose();
                }
            }
        }
    }
}
