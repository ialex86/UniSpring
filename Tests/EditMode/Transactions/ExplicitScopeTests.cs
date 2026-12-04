using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace UniSpring.Transactions.Tests
{
    [TestFixture]
    public sealed class ExplicitScopeTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void Explicit_Scope_Delivers_Only_The_Chosen_Outcome_After_Store_Disposal(bool commit)
        {
            var manager = new TransactionInterceptorTests.RecordingTransactionManager();
            var callbacks = new List<string>();
            TransactionSynchronization.AfterRollback(() => callbacks.Add("outside"));
            using (var scope = manager.BeginScope())
            {
                Assert.IsTrue(TransactionSynchronization.IsActive);
                TransactionSynchronization.AfterCommit(() => callbacks.Add("commit:" + (manager.Current.Value == null)));
                TransactionSynchronization.AfterRollback(() => callbacks.Add("rollback:" + (manager.Current.Value == null)));
                if (commit)
                    scope.Commit();
                Assert.IsEmpty(callbacks);
            }
            CollectionAssert.AreEqual(new[] { "begin", commit ? "commit" : "rollback", "dispose" }, manager.Events);
            CollectionAssert.AreEqual(new[] { (commit ? "commit" : "rollback") + ":True" }, callbacks);
            Assert.IsFalse(TransactionSynchronization.IsActive);
        }

        [Test]
        public void Failed_Commit_Fires_Rollback_Synchronization_And_Disposes_Exactly_Once()
        {
            var manager = new FailingManager();
            int rolledBack = 0, committed = 0;
            var scope = manager.BeginScope();
            try
            {
                TransactionSynchronization.AfterCommit(() => committed++);
                TransactionSynchronization.AfterRollback(() => rolledBack++);
                Assert.Throws<InvalidOperationException>(scope.Commit);
            }
            finally { scope.Dispose(); scope.Dispose(); }
            Assert.AreEqual(1, rolledBack);
            Assert.AreEqual(0, committed);
            Assert.AreEqual(1, manager.Disposals);
            Assert.IsFalse(TransactionSynchronization.IsActive);
        }

        private sealed class FailingManager : ITransactionManager
        {
            public int Disposals;
            public ITransaction Begin() => new Scope(this);
            private sealed class Scope : ITransaction
            {
                private readonly FailingManager m_Owner;
                public Scope(FailingManager owner) => m_Owner = owner;
                public void Commit() => throw new InvalidOperationException("commit failed");
                public void Rollback() => Assert.Fail("commit already attempted");
                public void Dispose() => m_Owner.Disposals++;
            }
        }
    }
}
