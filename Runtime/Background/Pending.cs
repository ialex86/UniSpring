using System;
using System.Collections.Generic;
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

        /// <summary>Optional shared FIFO name. Only one body in that lane runs at a time.</summary>
        public string Queue { get; set; }

        /// <summary>Use a method-specific FIFO if no explicit Queue is given.</summary>
        public bool Sequential { get; set; }

        /// <summary>Replace an older waiting request with an equal key, without crossing a FIFO boundary.</summary>
        public string LatestBy { get; set; }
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

        internal abstract void CancelForStop();

        internal virtual void Reject(Exception error) => CancelForStop();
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
        private List<Action<T>> m_ThenMore;
        private List<Action<Exception>> m_CatchMore;
        // Only edge insertion needs the graph gate. State transitions hold one result lock at a time.
        private static readonly object s_FollowGate = new object();
        private List<Pending<T>> m_Followers;
        private bool m_Observed;
        private bool m_Delivered;
        private Pending<T> m_Following;
        private Action<T, bool> m_Ended;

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
        /// The container stopped before delivery, or the body threw an <see cref="OperationCanceledException"/>.
        /// <see cref="Failure"/> is the cancellation exception. Not the same as the caller's <see cref="Discard"/>.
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
                if (m_State != Dropped && (m_Shared == null || !m_Shared.IsStopping))
                {
                    if (m_Then == null)
                        m_Then = then;
                    else
                    {
                        if (m_ThenMore == null) m_ThenMore = new List<Action<T>>();
                        m_ThenMore.Add(then);
                    }
                }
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
                if (m_State != Dropped && (m_Shared == null || !m_Shared.IsStopping))
                {
                    if (m_Catch == null)
                        m_Catch = failed;
                    else
                    {
                        if (m_CatchMore == null) m_CatchMore = new List<Action<Exception>>();
                        m_CatchMore.Add(failed);
                    }
                }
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
            Pending<T> inner;
            List<Pending<T>> followers;
            Action<T, bool> ended;
            lock (m_Lock)
            {
                if (m_State == Dropped || m_State == Broken && m_Failure is OperationCanceledException)
                    return;
                ended = m_State == Waiting ? m_Ended : null;
                m_Ended = null;
                m_State = Dropped;
                m_Value = null;
                m_Failure = null;
                ClearCallbacks();
                inner = m_Following;
                m_Following = null;
                followers = m_Followers;
                m_Followers = null;
            }
            inner?.Detach(this);
            Ended(ended, null, false);
            if (m_Shared != null)
            {
                m_Shared.Finished(this);
                m_Shared.DiscardSerial(this);
            }
            if (followers != null)
                PublishFollowers(followers, null, new OperationCanceledException(
                    "UniSpring Background: the inner result was discarded."), false);
        }

        /// <summary>A pool thread, before the body: false when the result was discarded meanwhile.</summary>
        internal bool Begin()
        {
            lock (m_Lock)
                return m_State == Waiting;
        }

        internal void Complete(T value) => Finish(value, null);

        internal override void Reject(Exception error) => Fail(error);

        internal void Fail(Exception failure) => Finish(null, failure ?? new InvalidOperationException(
            "UniSpring Background: a failed result must have an exception."));

        private void Finish(T value, Exception failure)
        {
            List<Pending<T>> followers;
            if (!TryFinish(value, failure, out followers))
                return;
            if (followers == null)
                Queue();
            else
                PublishFollowers(followers, value, failure, true);
        }

        // Capture the outcome and all dependants in the same critical section. Detach only after
        // releasing this lock, so terminal transitions never acquire two Pending locks at once.
        private bool TryFinish(T value, Exception failure, out List<Pending<T>> followers)
        {
            Pending<T> inner;
            Action<T, bool> ended;
            lock (m_Lock)
            {
                followers = null;
                if (m_State != Waiting)
                    return false;
                m_Value = value;
                m_Failure = failure;
                m_State = failure == null ? Done : Broken;
                ended = m_Ended;
                m_Ended = null;
                inner = m_Following;
                m_Following = null;
                followers = m_Followers;
                m_Followers = null;
                if (failure != null && followers != null && followers.Count != 0)
                    m_Observed = true;
            }
            inner?.Detach(this);
            Ended(ended, value, failure == null);
            return true;
        }

        // First publish terminal states to the entire graph, then schedule user delivery. Reuse the
        // detached follower list as a work queue: deep chains do not recurse or allocate per link.
        private void PublishFollowers(List<Pending<T>> followers, T value, Exception failure, bool deliverSelf)
        {
            for (var index = 0; index < followers.Count; index++)
            {
                List<Pending<T>> next;
                if (!followers[index].TryFinish(value, failure, out next))
                {
                    followers[index] = null;
                    continue;
                }
                if (next != null)
                    followers.AddRange(next);
            }
            if (deliverSelf)
                QueueAfterFollow();
            foreach (var follower in followers)
                follower?.QueueAfterFollow();
        }

        private void QueueAfterFollow()
        {
            try { Queue(); }
            catch (Exception exception)
            {
                GameLog.Error("Background: delivering a followed result failed.", exception);
            }
        }

        // Called with m_Lock held.
        private void ClearCallbacks()
        {
            m_Then = null;
            m_Catch = null;
            m_ThenMore = null;
            m_CatchMore = null;
        }

        internal override void CancelForStop()
        {
            Pending<T> inner;
            List<Pending<T>> followers;
            Exception failure;
            Action<T, bool> ended = null;
            lock (m_Lock)
            {
                if (m_State == Waiting)
                {
                    ended = m_Ended;
                    m_State = Broken;
                    m_Failure = new OperationCanceledException("UniSpring Background: the container stopped.");
                }
                ClearCallbacks();
                if (m_State != Done)
                    m_Value = null;
                inner = m_Following;
                m_Following = null;
                followers = m_Followers;
                m_Followers = null;
                failure = m_Failure;
                m_Ended = null;
            }
            inner?.Detach(this);
            Ended(ended, null, false);
            if (followers != null)
                PublishFollowers(followers, null, failure, false);
        }

        /// <summary>
        /// For the package's own advice (caching): <paramref name="ended"/> is called once, with the value and true
        /// when the work ends with a result, or with null and false when it fails, is cancelled or discarded.
        /// It runs on the thread that ends the work (or here, when the work has ended) and not on the main thread;
        /// it is no delivery and does not observe a failure. It must be short.
        /// </summary>
        internal void WhenEnded(Action<T, bool> ended)
        {
            if (ended == null)
                throw new ArgumentNullException(nameof(ended));
            T value;
            bool done;
            lock (m_Lock)
            {
                if (m_State == Waiting)
                {
                    m_Ended += ended;
                    return;
                }
                done = m_State == Done;
                value = done ? m_Value : null;
            }
            Ended(ended, value, done);
        }

        /// <summary>
        /// A new result that ends as this one ends and is delivered through the same scheduler. Several callers can
        /// share one piece of work this way: the <see cref="Discard"/> of one of them leaves the work and the others.
        /// </summary>
        internal Pending<T> Share()
        {
            var shared = new Pending<T>(m_Shared);
            shared.Follow(this);
            return shared;
        }

        /// <summary>
        /// A result that is there already but, unlike <see cref="Pending.Of{T}"/>, is delivered as work's results
        /// are: by the scheduler's step on the main thread (never inside <see cref="Then"/>), and not after the
        /// container stopped. For advice that answers a call without running it (a cache hit).
        /// </summary>
        internal static Pending<T> Completed(BackgroundShared shared, T value)
        {
            var pending = new Pending<T>(shared);
            pending.Complete(value);
            return pending;
        }

        /// <summary>A failure of this result is someone's: its followers carry it to their callers (no "nothing caught it" log for this one).</summary>
        internal void MarkObserved()
        {
            lock (m_Lock)
                m_Observed = true;
        }

        private static void Ended(Action<T, bool> ended, T value, bool done)
        {
            if (ended == null)
                return;
            // each hook on its own: one that throws does not keep the others from running
            foreach (var hook in ended.GetInvocationList())
            {
                try { ((Action<T, bool>)hook)(value, done); }
                catch (Exception exception)
                {
                    GameLog.Error("Background: an end hook of a result failed.", exception);
                }
            }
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

            // The fast path above can return an already published success. Otherwise read the
            // entire terminal state or install an internal edge atomically, not through Then/Catch.
            T resolved = null;
            Exception failure = null;
            lock (s_FollowGate)
            {
                // All new edges use this gate. Concurrent completions only remove edges.
                var cursor = inner;
                while (cursor != null)
                {
                    if (ReferenceEquals(cursor, this))
                    {
                        failure = new InvalidOperationException("UniSpring Background: cyclic Pending dependency.");
                        break;
                    }
                    lock (cursor.m_Lock)
                        cursor = cursor.m_Following;
                }
                if (failure == null)
                {
                    lock (m_Lock)
                    {
                        if (m_State != Waiting || m_Following != null)
                            return;
                        lock (inner.m_Lock)
                        {
                            if (inner.m_State == Waiting)
                            {
                                if (inner.m_Followers == null)
                                    inner.m_Followers = new List<Pending<T>>();
                                inner.m_Followers.Add(this);
                                m_Following = inner;
                                return;
                            }
                            if (inner.m_State == Done)
                                resolved = inner.m_Value;
                            else if (inner.m_State == Dropped)
                                failure = new OperationCanceledException("UniSpring Background: the inner result was discarded.");
                            else
                            {
                                failure = inner.m_Failure ?? new InvalidOperationException(
                                    "UniSpring Background: the inner result failed without an exception.");
                                inner.m_Observed = true;
                            }
                        }
                    }
                }
            }
            Finish(resolved, failure);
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
            {
                if (!m_Shared.Deliver(this))
                    CancelForStop();
            }
            else
                Deliver();
        }

        private void Detach(Pending<T> follower)
        {
            lock (m_Lock)
            {
                if (m_Followers == null)
                    return;
                m_Followers.Remove(follower);
                if (m_Followers.Count == 0)
                    m_Followers = null;
            }
        }

        internal override void Deliver()
        {
            if (m_Shared != null && m_Shared.IsStopping)
            {
                CancelForStop();
                return;
            }
            Action<T> then;
            Action<Exception> failed;
            List<Action<T>> thenMore;
            List<Action<Exception>> catchMore;
            T value;
            Exception failure;
            lock (m_Lock)
            {
                if (m_State != Done && m_State != Broken)
                    return;
                then = m_State == Done ? m_Then : null;
                failed = m_State == Broken ? m_Catch : null;
                thenMore = m_State == Done ? m_ThenMore : null;
                catchMore = m_State == Broken ? m_CatchMore : null;
                value = m_Value;
                failure = m_Failure;
                m_Then = null;
                m_Catch = null;
                m_ThenMore = null;
                m_CatchMore = null;
                var hasCatch = failed != null || catchMore != null && catchMore.Count > 0;
                var unheard = m_Shared != null && m_State == Broken && !hasCatch && !m_Observed && !m_Delivered &&
                              !(m_Failure is OperationCanceledException);
                m_Delivered = true;
                m_Observed |= hasCatch;
                if (unheard)
                    failed = Unheard;
            }

            if (m_Shared != null)
                m_Shared.Finished(this);

            if (then != null && (m_Shared == null || !m_Shared.IsStopping)) InvokeCallback(then, value);
            if (thenMore != null)
                foreach (var callback in thenMore)
                {
                    if (m_Shared != null && m_Shared.IsStopping) break;
                    InvokeCallback(callback, value);
                }
            if (failed != null && (m_Shared == null || !m_Shared.IsStopping)) InvokeCallback(failed, failure);
            if (catchMore != null)
                foreach (var callback in catchMore)
                {
                    if (m_Shared != null && m_Shared.IsStopping) break;
                    InvokeCallback(callback, failure);
                }
        }

        private static void InvokeCallback<TArgument>(Action<TArgument> callback, TArgument argument)
        {
            try { callback(argument); }
            catch (Exception exception) { GameLog.Error("Background: an [Async] callback failed.", exception); }
        }

        private static void Unheard(Exception failure)
            => GameLog.Error("Background: an [Async] call failed and nothing caught it.", failure);
    }
}
