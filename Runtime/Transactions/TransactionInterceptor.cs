using System;
using System.Reflection;
using UniSpring.DependencyInjection;

namespace UniSpring.Transactions
{
    /// <summary>
    /// The advice behind <see cref="TransactionalAttribute"/>: a
    /// <see cref="ITransactionManager.Begin"/> around the whole call, and
    /// around its task for an async method. The transaction is committed when
    /// the call succeeds; by default it is rolled back when the method throws.
    /// Set <see cref="TransactionalAttribute.RollbackOnError"/> to false for an explicit partial commit.
    /// <para>
    /// The container creates this interceptor during warm-up, so the package
    /// ships a manager that refuses to begin until the application registers
    /// its own. Mark an <see cref="ITransactionManager"/> implementation with
    /// <c>[Service]</c> and <c>[Primary]</c>, or pass an instance to
    /// <c>RegisterInstance&lt;ITransactionManager&gt;</c> before warm-up.
    /// </para>
    /// </summary>
    [Component]
    [Lifetime(BeanLifetime.Application)]
    public sealed class TransactionInterceptor : ScopeInterceptor
    {
        private readonly ITransactionManager m_Transactions;

        public TransactionInterceptor(ITransactionManager transactions)
        {
            m_Transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
        }

        protected override bool Applies(MethodInfo targetMethod)
            => targetMethod.IsDefined(typeof(TransactionalAttribute), true);

        protected override IDisposable Open(IMethodInvocation invocation)
        {
            var transaction = m_Transactions.Begin() ?? throw new InvalidOperationException(
                "ITransactionManager.Begin returned no transaction for " +
                invocation.TargetMethod.DeclaringType?.FullName + "." + invocation.TargetMethod.Name + ".");
            return new AdviceScope(new TransactionBoundaryScope(transaction), RollbackOnError(invocation.TargetMethod));
        }

        protected override void Complete(IDisposable scope, Exception error)
        {
            var transaction = (AdviceScope)scope;
            if (error != null && transaction.RollbackOnError)
                transaction.Rollback();
            else
                transaction.Commit(); // a commit that throws marks the boundary rolled back itself
        }

        private static bool RollbackOnError(MethodInfo targetMethod)
        {
            var attribute = targetMethod.GetCustomAttribute<TransactionalAttribute>(true);
            return attribute != null && attribute.RollbackOnError;
        }

        private sealed class AdviceScope : IDisposable
        {
            private readonly ITransaction m_Transaction;
            public bool RollbackOnError { get; }

            public AdviceScope(ITransaction transaction, bool rollbackOnError)
            {
                m_Transaction = transaction;
                RollbackOnError = rollbackOnError;
            }

            public void Commit() => m_Transaction.Commit();
            public void Rollback() => m_Transaction.Rollback();
            public void Dispose() => m_Transaction.Dispose();
        }
    }
}
