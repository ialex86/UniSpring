using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading;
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
                => advice.RunFor(invocation, () => TaskOutcome.Box((Task)invocation.Proceed()));
        }

        internal sealed class Typed<T> : TaskAdviceShape
        {
            internal override object Invoke(TaskInterceptor advice, IMethodInvocation invocation)
                => advice.RunFor(invocation, () => (Task<T>)invocation.Proceed() ??
                    throw new InvalidOperationException("The method returned no task."));
        }
    }

    // An await observes only one exception, and an async builder treats every thrown OCE as cancellation.
    // Mirror the original task explicitly after the advice has finished its cleanup.
    internal static class TaskOutcome
    {
        private static readonly ConcurrentDictionary<Type, bool> s_Awaitables = new ConcurrentDictionary<Type, bool>();
        internal static bool IsAwaitable(Type type) => s_Awaitables.GetOrAdd(type,
            value => typeof(Task).IsAssignableFrom(value) || value.GetMethod("GetAwaiter", Type.EmptyTypes) != null);

        internal static TaskCompletionSource<T> Completion<T>()
            => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal static void Publish<T>(TaskCompletionSource<T> completion, Task original, T result, Exception error)
        {
            if (original != null && original.IsFaulted)
                completion.TrySetException(original.Exception.InnerExceptions);
            else if (error is OperationCanceledException cancelled)
                completion.TrySetCanceled(cancelled.CancellationToken);
            else if (error != null)
                completion.TrySetException(error);
            else if (original != null && original.IsCanceled)
                completion.TrySetCanceled();
            else
                completion.TrySetResult(result);
        }

        internal static Task<object> Box(Task task)
        {
            if (task == null)
                throw new InvalidOperationException("The method returned no task.");
            var completion = Completion<object>();
            _ = BoxCore(task, completion);
            return completion.Task;
        }

        private static async Task BoxCore(Task task, TaskCompletionSource<object> completion)
        {
            Exception error = null;
            try { await task.ConfigureAwait(false); }
            catch (Exception failure) { error = failure; }
            Publish(completion, task, null, error);
        }

        internal static Task<T> Flatten<T>(Task<Task<T>> outer)
        {
            var completion = Completion<T>();
            _ = FlattenCore(outer, completion);
            return completion.Task;
        }

        private static async Task FlattenCore<T>(Task<Task<T>> outer, TaskCompletionSource<T> completion)
        {
            Task original = outer;
            T value = default;
            Exception error = null;
            try
            {
                var inner = await outer.ConfigureAwait(false) ?? throw new InvalidOperationException("The method returned no task.");
                original = inner;
                value = await inner.ConfigureAwait(false);
            }
            catch (Exception failure) { error = failure; }
            Publish(completion, original, value, error);
        }

        // Cancel this consumer's wait, never the shared producer. If completion is already observable it wins.
        internal static Task<T> Wait<T>(Task<T> task, CancellationToken token)
        {
            if (!token.CanBeCanceled || task.IsCompleted)
                return task;
            return WaitCore(task, token);
        }

        private static Task<T> WaitCore<T>(Task<T> task, CancellationToken token)
        {
            var completion = Completion<T>();
            _ = WaitCoreAsync(task, token, completion);
            return completion.Task;
        }

        private static async Task WaitCoreAsync<T>(Task<T> task, CancellationToken token, TaskCompletionSource<T> completion)
        {
            try
            {
                var signal = Completion<bool>();
                CancellationTokenRegistration registration;
                if (ExecutionContext.IsFlowSuppressed()) registration = token.Register(() => signal.TrySetResult(true));
                else using (ExecutionContext.SuppressFlow()) registration = token.Register(() => signal.TrySetResult(true));
                using (registration)
                {
                    await Task.WhenAny(task, signal.Task).ConfigureAwait(false);
                    if (!task.IsCompleted)
                    {
                        completion.TrySetCanceled(token);
                        return;
                    }
                    T value = default;
                    Exception error = null;
                    try { value = await task.ConfigureAwait(false); }
                    catch (Exception failure) { error = failure; }
                    Publish(completion, task, value, error);
                }
            }
            catch (Exception error) { Publish(completion, null, default, error); }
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
