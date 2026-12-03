using System;
using UniSpring.Background.Internal;
using UniSpring.Logging;

namespace UniSpring.Background
{
    /// <summary>
    /// A method whose work runs once on the background pool, in the spirit of Spring's <c>@Async</c>. Put it on a
    /// bean method that implements an interface method and returns <see cref="Pending{T}"/>: the caller gets the
    /// pending result at once, the body runs on a pool thread, and <see cref="Pending{T}.Then"/> is called on the
    /// main thread when it is done. The body returns <see cref="Pending.Of{T}"/>. As with every advice, only calls
    /// through the interface are intercepted. The arguments are read on the pool thread: do not change them after
    /// the call. A call allocates — it is for one-off work, never for something asked every frame (that is a
    /// <see cref="BackgroundAttribute"/> computation).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
    public sealed class AsyncAttribute : Attribute
    {
        public BackgroundPriority Priority { get; set; } = BackgroundPriority.Normal;
    }

    /// <summary>The ways to make a <see cref="Pending{T}"/> that is already through: what an [Async] method returns.</summary>
    public abstract class Pending
    {
        internal Pending()
        {
        }

        /// <summary>A result that is there.</summary>
        public static Pending<T> Of<T>(T value) where T : class
        {
            var pending = new Pending<T>(null);
            pending.Complete(value);
            return pending;
        }

        /// <summary>A failure that is there.</summary>
        public static Pending<T> Failed<T>(Exception failure) where T : class
        {
            var pending = new Pending<T>(null);
            pending.Fail(failure ?? new InvalidOperationException("Pending.Failed was given no exception."));
            return pending;
        }

        /// <summary>Main thread: calls what waits for this result.</summary>
        internal abstract void Deliver();
    }

    /// <summary>
    /// The result of an <see cref="AsyncAttribute"/> call, on its way. Its members are safe on any thread; the
    /// callbacks are called on the main thread, by the scheduler's step.
    /// </summary>
    public sealed class Pending<T> : Pending where T : class
    {
        private const int Waiting = 0;
        private const int Done = 1;
        private const int Broken = 2;
        private const int Dropped = 3;

        private readonly object m_Lock = new object();
        private readonly BackgroundShared m_Shared;
        private int m_State;
        private T m_Value;
        private Exception m_Failure;
        private Action<T> m_Then;
        private Action<Exception> m_Catch;
        private bool m_Observed;
        private bool m_Delivered;

        internal Pending(BackgroundShared shared)
        {
            m_Shared = shared;
        }

        /// <summary>The work ended: with a result, or with <see cref="Failure"/>.</summary>
        public bool IsDone
        {
            get
            {
                lock (m_Lock)
                    return m_State == Done || m_State == Broken;
            }
        }

        public bool IsDiscarded
        {
            get
            {
                lock (m_Lock)
                    return m_State == Dropped;
            }
        }

        /// <summary>
        /// The work never ran: the pool stopped first (the container is stopping). <see cref="Failure"/> is then an
        /// <see cref="OperationCanceledException"/>. Not the same as <see cref="Discard"/>, which the caller asks for.
        /// </summary>
        public bool IsCancelled
        {
            get
            {
                lock (m_Lock)
                    return m_State == Broken && m_Failure is OperationCanceledException;
            }
        }

        /// <summary>What the work failed with; null while it runs and when it did not fail.</summary>
        public Exception Failure
        {
            get
            {
                lock (m_Lock)
                {
                    m_Observed |= m_State == Broken;
                    return m_Failure;
                }
            }
        }

        /// <summary>The result, when the work ended with one.</summary>
        public bool TryTake(out T value)
        {
            lock (m_Lock)
            {
                value = m_State == Done ? m_Value : null;
                return m_State == Done;
            }
        }

        /// <summary>Main thread, once: <paramref name="then"/> gets the result (not called after a failure or <see cref="Discard"/>).</summary>
        public Pending<T> Then(Action<T> then)
        {
            if (then == null)
                throw new ArgumentNullException(nameof(then));
            lock (m_Lock)
            {
                if (m_State != Dropped)
                    m_Then += then;
            }

            Queue();
            return this;
        }

        /// <summary>Main thread, once: <paramref name="failed"/> gets what the work failed with.</summary>
        public Pending<T> Catch(Action<Exception> failed)
        {
            if (failed == null)
                throw new ArgumentNullException(nameof(failed));
            lock (m_Lock)
            {
                if (m_State != Dropped)
                    m_Catch += failed;
            }

            Queue();
            return this;
        }

        /// <summary>
        /// The result is not wanted: work that has not begun never does, work that runs is thrown away when it
        /// ends, and nothing is called.
        /// </summary>
        public void Discard()
        {
            lock (m_Lock)
            {
                m_State = Dropped;
                m_Value = null;
                m_Then = null;
                m_Catch = null;
            }
        }

        /// <summary>A pool thread, before the body: false when the result was discarded meanwhile.</summary>
        internal bool Begin()
        {
            lock (m_Lock)
                return m_State == Waiting;
        }

        internal void Complete(T value)
        {
            lock (m_Lock)
            {
                if (m_State != Waiting)
                    return;
                m_Value = value;
                m_State = Done;
            }

            Queue();
        }

        internal void Fail(Exception failure)
        {
            lock (m_Lock)
            {
                if (m_State != Waiting)
                    return;
                m_Failure = failure;
                m_State = Broken;
            }

            Queue();
        }

        /// <summary>The work will never run: ends as a failure with an <see cref="OperationCanceledException"/>.</summary>
        internal void Cancel(string why) => Fail(new OperationCanceledException("UniSpring Background: " + why + "."));

        /// <summary>Ends this result as <paramref name="inner"/> (what the body returned) ended.</summary>
        internal void Follow(Pending<T> inner)
        {
            if (inner == null)
            {
                Complete(null);
                return;
            }

            T value;
            if (inner.TryTake(out value))
            {
                Complete(value);
                return;
            }

            Fail(inner.Failure ?? new InvalidOperationException(
                "An [Async] method must return a result that is there (Pending.Of or Pending.Failed)."));
        }

        /// <summary>There is something to call: by the scheduler's next step, or here when no scheduler knows this result.</summary>
        private void Queue()
        {
            lock (m_Lock)
            {
                if (m_State == Waiting || m_State == Dropped)
                    return;
            }

            if (m_Shared != null)
                m_Shared.Deliver(this);
            else
                Deliver();
        }

        internal override void Deliver()
        {
            Action<T> then;
            Action<Exception> failed;
            T value;
            Exception failure;
            lock (m_Lock)
            {
                if (m_State != Done && m_State != Broken)
                    return;
                then = m_State == Done ? m_Then : null;
                failed = m_State == Broken ? m_Catch : null;
                value = m_Value;
                failure = m_Failure;
                m_Then = null;
                m_Catch = null;
                var unheard = m_Shared != null && m_State == Broken && failed == null && !m_Observed && !m_Delivered &&
                              !(m_Failure is OperationCanceledException);
                m_Delivered = true;
                m_Observed |= failed != null;
                if (unheard)
                    failed = Unheard;
            }

            if (then != null)
                then(value);
            if (failed != null)
                failed(failure);
        }

        private static void Unheard(Exception failure)
            => GameLog.Error("Background: an [Async] call failed and nothing caught it.", failure);
    }
}
