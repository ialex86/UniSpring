using System;
using System.Threading.Tasks;
using UniSpring.DependencyInjection;

namespace UniSpring.Transactions
{
    /// <summary>
    /// The transaction advice as a plain call, for code that
    /// <see cref="TransactionalAttribute"/> cannot reach: IL2CPP builds (no
    /// run-time proxies), MonoBehaviours, private methods and classes resolved
    /// by their own type. The rules are the same as for the attribute: the
    /// transaction commits on success and rolls back on failure by default; it is always disposed.
    /// </summary>
    public static class TransactionManagerExtensions
    {
        /// <summary>Opens a synchronization-aware explicit transaction scope. Call Commit only after success;
        /// disposing an unfinished scope rolls back.</summary>
        public static ITransaction BeginScope(this ITransactionManager transactions)
            => new TransactionBoundaryScope(Begin(transactions));

        public static void Run(this ITransactionManager transactions, Action work, bool rollbackOnError = true)
        {
            if (work == null)
                throw new ArgumentNullException(nameof(work));
            foreach (var callback in work.GetInvocationList())
            {
                if (callback.Method.IsDefined(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false))
                    throw new InvalidOperationException("Run cannot execute async void work; use RunAsync.");
            }

            var transaction = Begin(transactions);
            var boundary = TransactionSynchronization.Enter();
            Exception primary = null;
            try
            {
                try
                {
                    work();
                }
                catch (Exception exception)
                {
                    FinishAfterFailure(transaction, rollbackOnError, exception, boundary);
                    throw;
                }

                CommitOrDrop(transaction, boundary);
            }
            catch (Exception exception)
            {
                primary = exception;
                throw;
            }
            finally
            {
                try
                {
                    DisposeAfterCall(transaction, primary);
                }
                finally
                {
                    boundary.Dispose();
                }
            }
        }

        public static T Run<T>(this ITransactionManager transactions, Func<T> work, bool rollbackOnError = true)
        {
            if (work == null)
                throw new ArgumentNullException(nameof(work));
            if (typeof(Task).IsAssignableFrom(typeof(T)) || typeof(T).GetMethod("GetAwaiter", Type.EmptyTypes) != null)
            {
                throw new InvalidOperationException(
                    "Run would commit before the returned task or awaitable completes; use RunAsync for asynchronous work.");
            }

            var transaction = Begin(transactions);
            var boundary = TransactionSynchronization.Enter();
            Exception primary = null;
            try
            {
                T result;
                try
                {
                    result = work();
                    if (!ReferenceEquals(result, null) && result.GetType() != typeof(T) && TaskOutcome.IsAwaitable(result.GetType()))
                        throw new InvalidOperationException("Run received an awaitable result; use RunAsync.");
                }
                catch (Exception exception)
                {
                    FinishAfterFailure(transaction, rollbackOnError, exception, boundary);
                    throw;
                }

                CommitOrDrop(transaction, boundary);
                return result;
            }
            catch (Exception exception)
            {
                primary = exception;
                throw;
            }
            finally
            {
                try
                {
                    DisposeAfterCall(transaction, primary);
                }
                finally
                {
                    boundary.Dispose();
                }
            }
        }

        /// <summary>
        /// Keeps the transaction until the task of <paramref name="work"/>
        /// completes. Commit, rollback and dispose run on the thread that
        /// completes it.
        /// </summary>
        public static Task RunAsync(this ITransactionManager transactions, Func<Task> work, bool rollbackOnError = true)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            return RunAsync<object>(transactions, () => TaskOutcome.Box(work()), rollbackOnError);
        }

        public static Task<T> RunAsync<T>(this ITransactionManager transactions, Func<Task<T>> work, bool rollbackOnError = true)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            var completion = TaskOutcome.Completion<T>();
            _ = RunAsyncCore(transactions, work, rollbackOnError, completion);
            return completion.Task;
        }

        private static async Task RunAsyncCore<T>(ITransactionManager transactions, Func<Task<T>> work,
            bool rollbackOnError, TaskCompletionSource<T> completion)
        {
            ITransaction transaction = null;
            TransactionSynchronization.Boundary boundary = null;
            Task<T> task = null;
            T result = default;
            Exception primary = null;
            try
            {
                transaction = Begin(transactions);
                boundary = TransactionSynchronization.Enter();
                try
                {
                    task = work() ?? throw new InvalidOperationException("The transactional work returned no task.");
                    result = await task.ConfigureAwait(false);
                }
                catch (Exception error) { primary = error; }
                if (primary == null) CommitOrDrop(transaction, boundary);
                else FinishAfterFailure(transaction, rollbackOnError, primary, boundary);
            }
            catch (Exception error) { primary = primary ?? error; }
            finally
            {
                try { if (transaction != null) DisposeAfterCall(transaction, primary); }
                catch (Exception error) { primary = primary ?? error; }
                finally
                {
                    try { boundary?.Dispose(); }
                    catch (Exception error) { primary = primary ?? error; }
                }
            }
            TaskOutcome.Publish(completion, task, result, primary);
        }

        private static ITransaction Begin(ITransactionManager transactions)
        {
            if (transactions == null)
                throw new ArgumentNullException(nameof(transactions));
            return transactions.Begin() ?? throw new InvalidOperationException(
                "ITransactionManager.Begin returned no transaction.");
        }

        /// <summary>The work failed: its exception stays the one the caller sees.</summary>
        private static void FinishAfterFailure(
            ITransaction transaction, bool rollbackOnError, Exception primary, TransactionSynchronization.Boundary boundary)
        {
            if (rollbackOnError)
                boundary.RolledBack();
            try
            {
                if (rollbackOnError)
                    transaction.Rollback();
                else
                    transaction.Commit();
            }
            catch (Exception cleanup)
            {
                // The commit did not happen either: nothing held for it runs.
                boundary.RolledBack();
                primary.Data["UniSpring.Transaction.CompletionFailure"] = cleanup.ToString();
            }
        }

        /// <summary>A commit that throws (a rollback-only transaction) drops the work held for after the commit.</summary>
        private static void CommitOrDrop(ITransaction transaction, TransactionSynchronization.Boundary boundary)
        {
            try
            {
                transaction.Commit();
            }
            catch
            {
                boundary.RolledBack();
                throw;
            }
        }

        private static void DisposeAfterCall(ITransaction transaction, Exception primary)
        {
            try
            {
                transaction.Dispose();
            }
            catch (Exception cleanup) when (primary != null)
            {
                primary.Data["UniSpring.Transaction.DisposeFailure"] = cleanup.ToString();
            }
        }
    }
}
