using System;
using System.Collections.Concurrent;
using UniSpring.DependencyInjection;
using UniSpring.Logging;

namespace UniSpring.Background.Internal
{
    /// <summary>
    /// What the scheduler and the [Async] advice share: the pool and the results waiting to be delivered on the
    /// main thread. A bean without dependencies, so the advice can have it while the container still warms up.
    /// </summary>
    [Component]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class BackgroundShared
    {
        private readonly ConcurrentQueue<Pending> m_Delivery = new ConcurrentQueue<Pending>();

        public BackgroundShared()
        {
            Pool = new WorkerPool(Environment.ProcessorCount);
        }

        public WorkerPool Pool { get; }

        /// <summary>Inline mode: an [Async] body runs on the calling thread.</summary>
        public volatile bool Inline;

        /// <summary>Any thread: the result has something to call on the main thread.</summary>
        public void Deliver(Pending pending) => m_Delivery.Enqueue(pending);

        /// <summary>Main thread: calls what waits for the results that ended.</summary>
        public void Deliver()
        {
            Pending pending;
            while (m_Delivery.TryDequeue(out pending))
            {
                try
                {
                    pending.Deliver();
                }
                catch (Exception exception)
                {
                    GameLog.Error("Background: a callback of an [Async] result failed.", exception);
                }
            }
        }
    }
}
