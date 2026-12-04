using System;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;

namespace UniSpring.Background
{
    public enum QueueOverflow { Reject, DropOldest, ReplaceLatest, Wait }

    /// <summary>Capacity includes the admitted head. Zero explicitly opts into an unbounded lane.</summary>
    public readonly struct QueueOptions
    {
        public int Capacity { get; }
        public QueueOverflow Overflow { get; }
        public QueueOptions(int capacity, QueueOverflow overflow = QueueOverflow.Reject)
        {
            if (capacity < 0 || !Enum.IsDefined(typeof(QueueOverflow), overflow))
                throw new ArgumentOutOfRangeException(nameof(capacity));
            Capacity = capacity;
            Overflow = overflow;
        }
        public static QueueOptions Default => new QueueOptions(256);
    }

    public sealed class BackgroundQueueFullException : InvalidOperationException
    {
        public BackgroundQueueFullException(string name) : base("Background queue is full: " + name) { }
    }

    public readonly struct BackgroundQueueStat
    {
        public readonly string Name;
        public readonly int Depth, Capacity, PeakDepth;
        public readonly long Accepted, Finished, Rejected, Dropped;
        public readonly double OldestWaitingMs, MaxWaitMs;
        internal BackgroundQueueStat(string name, int depth, int capacity, int peak, long accepted,
            long finished, long rejected, long dropped, double oldest, double maxWait)
        { Name = name; Depth = depth; Capacity = capacity; PeakDepth = peak; Accepted = accepted;
            Finished = finished; Rejected = rejected; Dropped = dropped; OldestWaitingMs = oldest; MaxWaitMs = maxWait; }
    }

    /// <summary>One-off synchronous bodies in a named FIFO on the existing background pool. Different lanes
    /// are independent. A barrier covers bodies admitted before it, not later work or physical disk durability.</summary>
    public interface IBackgroundQueue
    {
        Pending<T> Enqueue<T>(string queue, Func<T> work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default) where T : class;
        Pending<object> Enqueue(string queue, Action work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default);
        Pending<object> Barrier(string queue);
        void Configure(string queue, QueueOptions options);
        BackgroundQueueStat[] Snapshot();
        Pending<T> EnqueueLatest<T>(string queue, object key, Func<T> work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default) where T : class;
        Pending<object> EnqueueLatest(string queue, object key, Action work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default);
        Task<Pending<T>> EnqueueAsync<T>(string queue, Func<T> work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default) where T : class;
        Task<Pending<object>> EnqueueAsync(string queue, Action work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default);
    }

    [Component]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class BackgroundQueue : IBackgroundQueue
    {
        private readonly BackgroundShared m_Shared;
        public BackgroundQueue(BackgroundShared shared) => m_Shared = shared;

        public void Configure(string queue, QueueOptions options) => m_Shared.ConfigureQueue(queue, options);
        public BackgroundQueueStat[] Snapshot() => m_Shared.QueueStats();

        public Pending<T> Enqueue<T>(string queue, Func<T> work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default) where T : class
            => Submit(queue, work, priority, cancellationToken, null, false);

        public Pending<object> Enqueue(string queue, Action work, BackgroundPriority priority = BackgroundPriority.Normal,
            CancellationToken cancellationToken = default)
            => Enqueue<object>(queue, Wrap(work), priority, cancellationToken);

        public Pending<T> EnqueueLatest<T>(string queue, object key, Func<T> work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default) where T : class
            => Submit(queue, work, priority, cancellationToken, key ?? throw new ArgumentNullException(nameof(key)), false);

        public Pending<object> EnqueueLatest(string queue, object key, Action work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default)
            => EnqueueLatest<object>(queue, key, Wrap(work), priority, cancellationToken);

        public Pending<object> Barrier(string queue) => Submit<object>(queue, () => null, BackgroundPriority.Normal, default, null, true);

        private Pending<T> Submit<T>(string queue, Func<T> work, BackgroundPriority priority, CancellationToken token,
            object latestKey, bool barrier) where T : class
        {
            Validate(work, priority);
            var result = new Pending<T>(m_Shared);
            m_Shared.SubmitSerial(queue, new Work<T>(result, work, token), result, priority, token, latestKey, barrier);
            return result;
        }

        public async Task<Pending<T>> EnqueueAsync<T>(string queue, Func<T> work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default) where T : class
        {
            Validate(work, priority);
            var result = new Pending<T>(m_Shared);
            var item = new Work<T>(result, work, cancellationToken);
            // Waiting callers own their work until admitted; they never occupy a pool worker or a lane slot.
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (m_Shared.TrySubmitSerial(queue, item, result, priority, cancellationToken, null, false, true, out var space))
                    return result;
                await TaskOutcome.Wait(space, cancellationToken).ConfigureAwait(false);
            }
        }

        public Task<Pending<object>> EnqueueAsync(string queue, Action work,
            BackgroundPriority priority = BackgroundPriority.Normal, CancellationToken cancellationToken = default)
            => EnqueueAsync<object>(queue, Wrap(work), priority, cancellationToken);

        private static Func<object> Wrap(Action work)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            foreach (var callback in work.GetInvocationList())
                if (callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                    throw new ArgumentException("Async void is not a sequential background body.", nameof(work));
            return () => { work(); return null; };
        }

        private static void Validate<T>(Func<T> work, BackgroundPriority priority) where T : class
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            if (IsDeferredResult(typeof(T)))
                throw new ArgumentException("A sequential background body must return its finished result, not an awaitable.", nameof(work));
            if (!Enum.IsDefined(typeof(BackgroundPriority), priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        }

        private static bool IsDeferredResult(Type type)
            => typeof(Task).IsAssignableFrom(type) || typeof(Pending).IsAssignableFrom(type) ||
               type == typeof(ValueTask) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>)) ||
               type.GetMethod("GetAwaiter", Type.EmptyTypes) != null;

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
                    var value = body();
                    // A caller can erase an awaitable's type by returning object or an interface.
                    // This cannot undo work already started by a body, but must not report it as success.
                    if (value != null && value.GetType() != typeof(T) && IsDeferredResult(value.GetType()))
                        throw new InvalidOperationException("A sequential background body returned an awaitable instead of a finished result.");
                    m_Result.Complete(value);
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
