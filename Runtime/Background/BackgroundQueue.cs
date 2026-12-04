using System;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;

namespace UniSpring.Background
{
    /// <summary>One-off synchronous bodies in a named FIFO on the existing background pool. Different lanes
    /// are independent. A barrier covers bodies admitted before it, not later work or physical disk durability.</summary>
    public interface IBackgroundQueue
    {
        Pending<T> Enqueue<T>(string queue, Func<T> work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default) where T : class;
        Pending<object> Enqueue(string queue, Action work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default);
        Pending<object> Barrier(string queue);
    }

    [Component]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class BackgroundQueue : IBackgroundQueue
    {
        private readonly BackgroundShared m_Shared;
        public BackgroundQueue(BackgroundShared shared) => m_Shared = shared;

        public Pending<T> Enqueue<T>(string queue, Func<T> work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default) where T : class
        {
            if (work == null)
                throw new ArgumentNullException(nameof(work));
            if (typeof(Task).IsAssignableFrom(typeof(T)) || typeof(Pending).IsAssignableFrom(typeof(T)) ||
                typeof(T).GetMethod("GetAwaiter", Type.EmptyTypes) != null)
                throw new ArgumentException("A sequential background body must return its finished result, not an awaitable.", nameof(work));
            if ((int)priority < (int)BackgroundPriority.High || (int)priority > (int)BackgroundPriority.Low)
                throw new ArgumentOutOfRangeException(nameof(priority));
            var result = new Pending<T>(m_Shared);
            m_Shared.SubmitSerial(queue, new Work<T>(result, work, cancellationToken), result, priority);
            return result;
        }

        public Pending<object> Enqueue(string queue, Action work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default)
        {
            if (work == null)
                throw new ArgumentNullException(nameof(work));
            foreach (var callback in work.GetInvocationList())
                if (callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                    throw new ArgumentException("Async void is not a sequential background body.", nameof(work));
            return Enqueue<object>(queue, () => { work(); return null; }, priority, cancellationToken);
        }

        public Pending<object> Barrier(string queue) => Enqueue<object>(queue, () => null);

        private sealed class Work<T> : IPoolWork where T : class
        {
            private readonly Pending<T> m_Result;
            private readonly CancellationToken m_Cancellation;
            private Func<T> m_Body;
            public Work(Pending<T> result, Func<T> body, CancellationToken cancellation)
            {
                m_Result = result;
                m_Body = body;
                m_Cancellation = cancellation;
            }

            public void Run(int worker)
            {
                var body = Interlocked.Exchange(ref m_Body, null);
                if (!m_Result.Begin())
                    return;
                try
                {
                    m_Cancellation.ThrowIfCancellationRequested();
                    m_Result.Complete(body());
                }
                catch (Exception error) { m_Result.Fail(error); }
            }

            public void Dropped()
            {
                Interlocked.Exchange(ref m_Body, null);
                m_Result.Cancel("the sequential queue stopped");
            }
        }
    }
}
