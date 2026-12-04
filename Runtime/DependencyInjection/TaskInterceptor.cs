using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Tasks;
using UnityEngine.Scripting;

namespace UniSpring.DependencyInjection
{
    /// <summary>Around advice which may asynchronously defer entry into the rest of the chain. Unlike a
    /// ScopeInterceptor, it can wait without blocking the calling thread. Only Task and Task&lt;T&gt; are supported.</summary>
    public abstract class TaskInterceptor : IMethodInterceptor
    {
        public bool Matches(MethodInfo targetMethod)
        {
            if (targetMethod == null || !Applies(targetMethod))
                return false;
            TaskAdviceShape.Validate(targetMethod);
            Validate(targetMethod);
            return true;
        }

        protected abstract bool Applies(MethodInfo method);
        protected virtual void Validate(MethodInfo method) { }
        protected abstract Task<T> Run<T>(IMethodInvocation invocation, Func<Task<T>> proceed);

        public object Invoke(IMethodInvocation invocation)
            => TaskAdviceShape.For(invocation.Method.ReturnType).Invoke(this, invocation);

        internal Task<T> RunFor<T>(IMethodInvocation invocation, Func<Task<T>> proceed) => Run(invocation, proceed);
    }

    internal abstract class TaskAdviceShape
    {
        private static readonly ConcurrentDictionary<Type, TaskAdviceShape> s_Shapes =
            new ConcurrentDictionary<Type, TaskAdviceShape>();

        internal static void Validate(MethodInfo method)
        {
            var type = method.ReturnType;
            if (method.ContainsGenericParameters || type != typeof(Task) &&
                (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Task<>)))
                throw new NotSupportedException("UniSpring task advice requires a closed Task or Task<T> method: " + method);
            foreach (var parameter in method.GetParameters())
                if (parameter.ParameterType.IsByRef)
                    throw new NotSupportedException("UniSpring task advice cannot defer ref/out parameters: " + method);
        }

        internal static TaskAdviceShape For(Type type) => s_Shapes.GetOrAdd(type, Create);
        private static TaskAdviceShape Create(Type type) => type == typeof(Task) ? new Plain() :
            (TaskAdviceShape)Activator.CreateInstance(typeof(Typed<>).MakeGenericType(type.GetGenericArguments()[0]), true);

        internal abstract object Invoke(TaskInterceptor advice, IMethodInvocation invocation);

        private sealed class Plain : TaskAdviceShape
        {
            internal override object Invoke(TaskInterceptor advice, IMethodInvocation invocation)
                => advice.RunFor(invocation, async () =>
                {
                    await ((Task)invocation.Proceed() ?? throw new InvalidOperationException("The method returned no task.")).ConfigureAwait(false);
                    return (object)null;
                });
        }

        internal sealed class Typed<T> : TaskAdviceShape
        {
            internal override object Invoke(TaskInterceptor advice, IMethodInvocation invocation)
                => advice.RunFor(invocation, () => (Task<T>)invocation.Proceed() ??
                    throw new InvalidOperationException("The method returned no task."));
        }
    }

    /// <summary>Referenced by generated player code to preserve the closed return adapters.</summary>
    [Preserve]
    public static class TaskAdviceAotHints
    {
        [Preserve]
        public static void Keep<T>()
        {
            var adapter = new TaskAdviceShape.Typed<T>();
            SynchronizedInterceptor.Keep<T>();
            SingleFlightInterceptor.Keep<T>();
            MethodScope.Keep<T>();
            if (adapter == null)
                throw new InvalidOperationException();
        }
    }
}
