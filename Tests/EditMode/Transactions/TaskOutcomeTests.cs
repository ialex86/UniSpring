using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UniSpring.DependencyInjection;

namespace UniSpring.Transactions.Tests
{
    public sealed class TaskOutcomeTests
    {
        public interface IProbe { Task Plain(Task task); Task<int> Typed(Task<int> task); }
        public sealed class Probe : IProbe
        {
            [Transactional]
            public Task Plain(Task task) => task;
            [Transactional]
            public Task<int> Typed(Task<int> task) => task;
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Task_Adapters_Preserve_All_Faults_And_Roll_Back(bool proxy, bool typed)
        {
            var manager = new TransactionInterceptorTests.RecordingTransactionManager();
            var service = AopProxies.Create<IProbe>(new Probe(), new TransactionInterceptor(manager));
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task result = proxy ? (typed ? (Task)service.Typed(gate.Task) : service.Plain(gate.Task)) :
                (typed ? (Task)manager.RunAsync(() => gate.Task) : manager.RunAsync(() => (Task)gate.Task));
            var errors = new Exception[] { new OperationCanceledException("fault"), new InvalidOperationException("second") };
            Assert.AreEqual(new[] { "begin" }, manager.Events.ToArray());
            gate.SetException(errors);
            Assert.IsTrue(SpinWait.SpinUntil(() => result.IsCompleted, TimeSpan.FromSeconds(5)));
            Assert.IsTrue(result.IsFaulted);
            Assert.IsFalse(result.IsCanceled);
            CollectionAssert.AreEqual(errors, result.Exception.InnerExceptions);
            Assert.AreEqual(new[] { "begin", "rollback", "dispose" }, manager.Events.ToArray());
            Assert.IsFalse(TransactionSynchronization.IsActive);
        }

        [Test]
        public void Cancellation_Rolls_Back_And_Delivers_Only_Rollback_Callbacks()
        {
            var manager = new TransactionInterceptorTests.RecordingTransactionManager();
            using (var token = new CancellationTokenSource())
            {
                int commits = 0, rollbacks = 0;
                var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var running = manager.RunAsync(() =>
                {
                    TransactionSynchronization.AfterCommit(() => commits++);
                    TransactionSynchronization.AfterRollback(() => rollbacks++);
                    return gate.Task;
                });
                token.Cancel(); gate.TrySetCanceled(token.Token);
                Assert.IsTrue(SpinWait.SpinUntil(() => running.IsCompleted, TimeSpan.FromSeconds(5)));
                Assert.IsTrue(running.IsCanceled);
                Assert.AreEqual(0, commits); Assert.AreEqual(1, rollbacks);
                CollectionAssert.AreEqual(new[] { "begin", "rollback", "dispose" }, manager.Events);
            }
        }

        [Test]
        public void Boxed_Task_Is_Not_Committed_By_Synchronous_Run()
        {
            var manager = new TransactionInterceptorTests.RecordingTransactionManager();
            Assert.Throws<InvalidOperationException>(() => manager.Run<object>(() => Task.CompletedTask));
            CollectionAssert.AreEqual(new[] { "begin", "rollback", "dispose" }, manager.Events);
        }
    }
}
