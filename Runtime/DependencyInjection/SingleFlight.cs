using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;

namespace UniSpring.DependencyInjection
{
    /// <summary>Shares an in-flight task for a key, not its cached result. The supplied work owns producer
    /// cancellation; each caller may cancel only its wait. Recursive waits fail rather than deadlock.</summary>
    public sealed class SingleFlight<TKey, TResult> : IDisposable
    {
        private readonly object m_Gate = new object();
        private readonly Dictionary<TKey, TaskCompletionSource<TResult>> m_Active;
        private bool m_Closed;

        public SingleFlight(IEqualityComparer<TKey> comparer = null)
        {
            m_Active = new Dictionary<TKey, TaskCompletionSource<TResult>>(comparer);
        }

        public Task<TResult> Run(TKey key, Func<Task<TResult>> work, CancellationToken waitCancellation = default)
        {
            if (work == null)
                throw new ArgumentNullException(nameof(work));
            if (waitCancellation.IsCancellationRequested)
                return Task.FromCanceled<TResult>(waitCancellation);
            TaskCompletionSource<TResult> completion;
            if (ReferenceEquals(key, null)) throw new ArgumentNullException(nameof(key));
            if (CoordinationFlow.Contains(this, active => m_Active.Comparer.Equals((TKey)active, key)))
                return Task.FromException<TResult>(new InvalidOperationException("Recursive SingleFlight call."));
            bool first;
            lock (m_Gate)
            {
                if (m_Closed) throw new ObjectDisposedException(nameof(SingleFlight<TKey, TResult>));
                first = !m_Active.TryGetValue(key, out completion);
                if (first)
                {
                    completion = TaskOutcome.Completion<TResult>();
                    m_Active.Add(key, completion);
                }
            }
            if (first) _ = RunFirst(key, work, completion);
            return TaskOutcome.Wait(completion.Task, waitCancellation);
        }

        private async Task RunFirst(TKey key, Func<Task<TResult>> work, TaskCompletionSource<TResult> completion)
        {
            var frame = CoordinationFlow.Enter(this, key);
            TResult result = default;
            Task<TResult> task = null;
            Exception failure = null;
            try
            {
                task = work() ?? throw new InvalidOperationException("The flight returned no task.");
                result = await task.ConfigureAwait(false);
            }
            catch (Exception error) { failure = error; }
            finally { frame.Dispose(); }
            lock (m_Gate)
            {
                TaskOutcome.Publish(completion, task, result, failure);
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
