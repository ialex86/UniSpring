using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using UniSpring.Logging;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using UnityEngine.Scripting;

namespace UniSpring.Background
{
    public readonly struct MainThreadStat
    {
        public readonly long Completed, Slow;
        public readonly double MaxMilliseconds, TotalMilliseconds;
        internal MainThreadStat(long completed, long slow, double max, double total)
        { Completed = completed; Slow = slow; MaxMilliseconds = max; TotalMilliseconds = total; }
    }

    /// <summary>Runs callbacks on the container's owning thread. From another thread they enter the existing
    /// Background delivery queue, sharing its frame budget. No caller ExecutionContext is copied to the queue.</summary>
    public interface IMainThreadDispatcher
    {
        bool IsMainThread { get; }
        double SlowCallbackMilliseconds { get; set; }
        MainThreadStat Stats { get; }
        void RequireMainThread();
        Task InvokeAsync(Action action, CancellationToken cancellationToken = default, bool alwaysQueue = false);
        Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default, bool alwaysQueue = false);
    }

    [Component]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class MainThreadDispatcher : IMainThreadDispatcher
    {
        private readonly BackgroundShared m_Shared;
        public MainThreadDispatcher(BackgroundShared shared) => m_Shared = shared;
        public bool IsMainThread => m_Shared.IsMainThread;
        public double SlowCallbackMilliseconds { get => m_Shared.SlowCallbackMilliseconds; set => m_Shared.SlowCallbackMilliseconds = value; }
        public MainThreadStat Stats => m_Shared.MainThreadStats;
        public void RequireMainThread()
        {
            if (!IsMainThread) throw new InvalidOperationException("Unity main thread required.");
        }

        public Task InvokeAsync(Action action, CancellationToken cancellationToken = default, bool alwaysQueue = false)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            foreach (var callback in action.GetInvocationList())
                if (callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                    throw new ArgumentException("Async void is not a synchronous main-thread callback.", nameof(action));
            return InvokeAsync<object>(() => { action(); return null; }, cancellationToken, alwaysQueue);
        }

        public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default, bool alwaysQueue = false)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<T>(cancellationToken);
            var delivery = new Delivery<T>(m_Shared, CoordinationFlow.Capture(action), cancellationToken);
            if (m_Shared.IsStopping)
                delivery.CancelForStop();
            else if (IsMainThread && !alwaysQueue)
                delivery.Deliver();
            else if (!m_Shared.Deliver(delivery))
                delivery.CancelForStop();
            return delivery.Task;
        }

        private sealed class Delivery<T> : Pending
        {
            private readonly TaskCompletionSource<T> m_Result =
                new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly BackgroundShared m_Shared;
            private Func<T> m_Action;
            private readonly CancellationToken m_Cancellation;
            private readonly CancellationTokenRegistration m_Registration;

            public Delivery(BackgroundShared shared, Func<T> action, CancellationToken cancellation)
            {
                m_Shared = shared;
                m_Action = action;
                m_Cancellation = cancellation;
                // Only the cancellation notification is retained, not the submitter's ambient context.
                if (ExecutionContext.IsFlowSuppressed())
                    m_Registration = cancellation.Register(Cancel);
                else
                    using (ExecutionContext.SuppressFlow())
                        m_Registration = cancellation.Register(Cancel);
            }

            public Task<T> Task => m_Result.Task;

            private void Cancel()
            {
                if (Interlocked.Exchange(ref m_Action, null) != null)
                    m_Result.TrySetCanceled(m_Cancellation);
            }

            internal override void Deliver()
            {
                var action = Interlocked.Exchange(ref m_Action, null);
                m_Registration.Dispose();
                if (action == null)
                    return;
                var started = Stopwatch.GetTimestamp();
                T value = default;
                Exception failure = null;
                try
                {
                    if (!m_Shared.IsMainThread) throw new InvalidOperationException("Unity main thread required.");
                    if (m_Shared.IsStopping) throw new OperationCanceledException("The dispatcher stopped.");
                    m_Cancellation.ThrowIfCancellationRequested();
                    value = action();
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    try { m_Shared.RecordMainThread(Stopwatch.GetTimestamp() - started); }
                    finally { TaskOutcome.Publish(m_Result, null, value, failure); }
                }
            }

            internal override void CancelForStop()
            {
                if (Interlocked.Exchange(ref m_Action, null) != null)
                    m_Result.TrySetCanceled();
                m_Registration.Dispose();
            }
        }
    }

    /// <summary>Starts a Task/Task&lt;T&gt; method on the main thread, before other advice opens a scope.
    /// Subsequent awaits obey the method's own synchronization-context choices.</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true)]
    public sealed class MainThreadAttribute : Attribute { public bool AlwaysQueue { get; set; } }

    /// <summary>Only instantiated by the preserved, never-executed generated AOT hint.</summary>
    [Preserve]
    public sealed class MainThreadTaskAotHint<T>
    {
        [Preserve]
        public MainThreadTaskAotHint(object unused) => MainThreadInterceptor.Keep<T>();
    }

    [Component]
    [Order(-7500)]
    internal sealed class MainThreadInterceptor : TaskInterceptor
    {
        private readonly IMainThreadDispatcher m_Dispatcher;
        private readonly ConcurrentDictionary<MethodInfo, ArgumentKey> m_Plans = new ConcurrentDictionary<MethodInfo, ArgumentKey>();
        public MainThreadInterceptor(IMainThreadDispatcher dispatcher) => m_Dispatcher = dispatcher;
        protected override bool Applies(MethodInfo method) => method.IsDefined(typeof(MainThreadAttribute), true);
        private static ArgumentKey Plan(MethodInfo method) => new ArgumentKey(method, null);
        protected override void Validate(MethodInfo method) => m_Plans.GetOrAdd(method, Plan);
        protected override Task<T> Run<T>(IMethodInvocation invocation, Func<Task<T>> proceed)
            => TaskOutcome.Flatten(m_Dispatcher.InvokeAsync(proceed, m_Plans.GetOrAdd(invocation.TargetMethod, Plan).Cancellation(invocation),
                invocation.TargetMethod.GetCustomAttribute<MainThreadAttribute>(true).AlwaysQueue));
        internal static void Keep<T>() => new MainThreadInterceptor(null).Run<T>(null, null);
    }
}
