using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace UniSpring.DependencyInjection
{
    /// <summary>Shares an in-flight task for a key, not its cached result. The first caller owns execution and
    /// cancellation; other callers receive that outcome. Do not recursively await the same flight.</summary>
    public sealed class SingleFlight<TKey, TResult> : IDisposable
    {
        private readonly object m_Gate = new object();
        private readonly Dictionary<TKey, TaskCompletionSource<TResult>> m_Active;
        private bool m_Closed;

        public SingleFlight(IEqualityComparer<TKey> comparer = null)
        {
            m_Active = new Dictionary<TKey, TaskCompletionSource<TResult>>(comparer);
        }

        public Task<TResult> Run(TKey key, Func<Task<TResult>> work)
        {
            if (work == null)
                throw new ArgumentNullException(nameof(work));
            TaskCompletionSource<TResult> completion;
            lock (m_Gate)
            {
                if (m_Closed)
                    throw new ObjectDisposedException(nameof(SingleFlight<TKey, TResult>));
                if (m_Active.TryGetValue(key, out completion))
                    return completion.Task;
                completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                m_Active.Add(key, completion);
            }
            _ = RunFirst(key, work, completion);
            return completion.Task;
        }

        private async Task RunFirst(TKey key, Func<Task<TResult>> work, TaskCompletionSource<TResult> completion)
        {
            TResult result = default;
            Task<TResult> task = null;
            Exception failure = null;
            try
            {
                task = work() ?? throw new InvalidOperationException("The flight returned no task.");
                result = await task.ConfigureAwait(false);
            }
            catch (Exception error) { failure = error; }
            lock (m_Gate)
            {
                // Preserve the underlying Task's status and all its failures. Await alone would
                // turn a faulted OperationCanceledException into cancellation and lose other faults.
                // No user continuation runs under this gate.
                if (task != null && task.IsFaulted)
                    completion.TrySetException(task.Exception.InnerExceptions);
                else if (failure is OperationCanceledException cancelled)
                    completion.TrySetCanceled(cancelled.CancellationToken);
                else if (failure != null)
                    completion.TrySetException(failure);
                else
                    completion.TrySetResult(result);
                m_Active.Remove(key);
            }
        }

        /// <summary>Closes admission; existing flights finish normally. The caller owns cancellation of work.</summary>
        public void Dispose()
        {
            lock (m_Gate)
                m_Closed = true;
        }
    }
}
