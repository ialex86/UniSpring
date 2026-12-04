using System;
using System.Collections.Concurrent;
using System.Reflection;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using UnityEngine.Scripting;

namespace UniSpring.Background
{
    /// <summary>Called only by generated player code to compile closed [Async] reflection factories for AOT.</summary>
    [Preserve]
    public static class AsyncAotHints
    {
        [Preserve]
        public static void Keep<T>() where T : class
        {
            // Never executed: the preserved generated caller forces IL2CPP to compile both closed constructors.
            var call = new AsyncCall<T>();
            var pending = new Pending<T>(null);
            if (call == null || pending == null)
                throw new InvalidOperationException();
        }
    }

    /// <summary>
    /// The advice behind <see cref="AsyncAttribute"/>: the call returns a <see cref="Pending{T}"/> at once and the
    /// method's body runs on the background pool (on the calling thread in inline mode).
    /// </summary>
    [Component]
    [Order(-10000)] // Outermost: scope/transaction advice must open around the body on its execution thread.
    [Lifetime(BeanLifetime.Application)]
    internal sealed class AsyncInterceptor : IMethodInterceptor
    {
        private readonly BackgroundShared m_Shared;
        private readonly ConcurrentDictionary<MethodInfo, Plan> m_Plans = new ConcurrentDictionary<MethodInfo, Plan>();

        public AsyncInterceptor(BackgroundShared shared)
        {
            m_Shared = shared ?? throw new ArgumentNullException(nameof(shared));
        }

        public bool Matches(MethodInfo targetMethod)
        {
            if (targetMethod == null || !targetMethod.IsDefined(typeof(AsyncAttribute), true))
                return false;
            if (ResultOf(targetMethod.ReturnType) == null)
                throw new NotSupportedException(
                    "[Async] " + targetMethod.DeclaringType?.FullName + "." + targetMethod.Name +
                    " must return Pending<T>: its caller gets the result later.");
            // Validate during bean creation, not after the first request was submitted.
            var attribute = targetMethod.GetCustomAttribute<AsyncAttribute>(true);
            if (attribute.Queue != null && string.IsNullOrWhiteSpace(attribute.Queue))
                throw new ArgumentException("[Async] Queue must be a non-empty name: " + targetMethod);
            if (!Enum.IsDefined(typeof(BackgroundPriority), attribute.Priority))
                throw new ArgumentOutOfRangeException(nameof(attribute.Priority));
            return true;
        }

        public object Invoke(IMethodInvocation invocation)
        {
            var plan = m_Plans.GetOrAdd(invocation.TargetMethod, MakePlan);
            var call = (AsyncCall)Activator.CreateInstance(plan.CallType, true);
            var pending = call.Begin(m_Shared, invocation, plan.Queue != null);
            if (plan.Queue != null)
            {
                m_Shared.SubmitSerial(plan.Queue, call, (Pending)pending, plan.Priority);
                return pending;
            }
            bool inline;
            if (!m_Shared.Admit(call, (Pending)pending, plan.Priority, out inline))
                call.Dropped();
            else if (inline)
                call.Run(0);
            return pending;
        }

        private static Plan MakePlan(MethodInfo targetMethod)
        {
            var attribute = (AsyncAttribute)Attribute.GetCustomAttribute(targetMethod, typeof(AsyncAttribute), true);
            var queue = attribute?.Queue;
            if (queue != null && string.IsNullOrWhiteSpace(queue))
                throw new ArgumentException("[Async] Queue must be a non-empty name: " + targetMethod);
            if (queue == null && attribute != null && attribute.Sequential)
                queue = "method:" + targetMethod.DeclaringType.AssemblyQualifiedName + ":" + targetMethod;
            return new Plan
            {
                Queue = queue,
                CallType = typeof(AsyncCall<>).MakeGenericType(ResultOf(targetMethod.ReturnType)),
                Priority = attribute != null ? attribute.Priority : BackgroundPriority.Normal
            };
        }

        /// <summary>T of Pending&lt;T&gt;; null for any other type.</summary>
        private static Type ResultOf(Type returned)
            => returned.IsGenericType && returned.GetGenericTypeDefinition() == typeof(Pending<>)
                ? returned.GetGenericArguments()[0]
                : null;

        private sealed class Plan
        {
            public Type CallType;
            public BackgroundPriority Priority;
            public string Queue;
        }
    }
}

namespace UniSpring.Background.Internal
{
    using System;
    using UniSpring.DependencyInjection;

    /// <summary>One [Async] call on its way through the pool.</summary>
    internal abstract class AsyncCall : IPoolWork
    {
        public abstract object Begin(BackgroundShared shared, IMethodInvocation invocation, bool sequential = false);

        public abstract void Run(int worker);

        /// <summary>The pool stopped (or was stopped already) before the body ran: the result is cancelled.</summary>
        public abstract void Dropped();
    }

    internal sealed class AsyncCall<T> : AsyncCall where T : class
    {
        private Pending<T> m_Pending;
        private IMethodInvocation m_Invocation;
        private bool m_Sequential;

        public override object Begin(BackgroundShared shared, IMethodInvocation invocation, bool sequential = false)
        {
            m_Sequential = sequential;
            m_Invocation = invocation;
            m_Pending = new Pending<T>(shared);
            return m_Pending;
        }

        public override void Run(int worker)
        {
            var invocation = m_Invocation;
            m_Invocation = null;
            if (!m_Pending.Begin())
                return;
            try
            {
                var inner = (Pending<T>)invocation.Proceed();
                if (m_Sequential && inner != null && !inner.IsDone && !inner.IsDiscarded)
                    throw new InvalidOperationException("A sequential [Async] body must return a completed Pending; " +
                        "waiting for another queued call can deadlock the lane.");
                m_Pending.Follow(inner);
            }
            catch (Exception exception)
            {
                m_Pending.Fail(exception);
            }
        }

        public override void Dropped()
        {
            m_Invocation = null;
            m_Pending.Cancel("the background pool stopped before the call ran");
        }
    }
}
