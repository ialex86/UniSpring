using System;

namespace UniSpring.Transactions
{
    /// <summary>
    /// Declarative transaction, in the spirit of Spring's <c>@Transactional</c>:
    /// the method runs inside one <see cref="ITransactionManager.Begin"/>, so
    /// every write it makes, in any module, lands as one step.
    /// <para>
    /// Put it on a bean method that implements an interface method; the
    /// container advises calls made through that interface. A call the bean
    /// makes to its own method, a private method, a MonoBehaviour or a class
    /// resolved by its class is not advised — use
    /// <see cref="ITransactionManager.Begin"/> there. An async method
    /// (<c>Task</c>, <c>Task&lt;T&gt;</c>) keeps its transaction until the task
    /// completes. <c>ValueTask</c> and iterators are refused at the bean's
    /// creation, because their work would outlive the transaction.
    /// </para>
    /// <para>
    /// By default a failure or cancellation rolls back the transaction. An application that deliberately
    /// persists partial changes on failure must explicitly select RollbackOnError = false.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
    public sealed class TransactionalAttribute : Attribute
    {
        /// <summary>
        /// When true (default), a failure or cancellation rolls back. False explicitly commits on failure.
        /// </summary>
        public bool RollbackOnError { get; set; } = true;
    }
}
