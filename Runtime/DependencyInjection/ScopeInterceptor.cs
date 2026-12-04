using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace UniSpring.DependencyInjection
{
    /// <summary>
    /// Around advice that holds a scope open for the whole call: opened before the method runs and disposed when it
    /// has finished — for a method that returns <see cref="Task"/> or <see cref="Task{TResult}"/>, when that task
    /// completes, not when the method returns its task. The scope is disposed whether the method succeeds or throws.
    /// An async method's scope stays in its own flow: whatever the scope sets in an <c>AsyncLocal</c> is seen by the
    /// method and every call it awaits, not by its caller after the call returns the task. Other awaitables
    /// (<c>ValueTask</c> and the like) are refused, so a scope never closes before the work it covers.
    /// </summary>
    public abstract class ScopeInterceptor : IMethodInterceptor
    {
        /// <summary>Whether the method is advised; whether it can be is checked here, at the bean's creation.</summary>
        public bool Matches(MethodInfo targetMethod)
        {
            if (targetMethod == null || !Applies(targetMethod))
                return false;
            RequireAdvisable(targetMethod);
            MethodScope.For(targetMethod.ReturnType);
            return true;
        }

        /// <summary>
        /// A generic method's return type is known only per call, and an iterator runs after it returns: either would
        /// let the scope close before the work it covers.
        /// </summary>
        private void RequireAdvisable(MethodInfo targetMethod)
        {
            var name = targetMethod.DeclaringType?.FullName + "." + targetMethod.Name;
            if (targetMethod.IsGenericMethodDefinition)
                throw new NotSupportedException(GetType().Name + " cannot advise the generic method " + name + ".");
            if (targetMethod.ReturnType == typeof(void) &&
                targetMethod.IsDefined(typeof(AsyncStateMachineAttribute), false))
                throw new NotSupportedException(GetType().Name + " cannot advise the async void method " + name +
                                                ": it runs on after the call returns, outside the scope.");
            if (targetMethod.IsDefined(typeof(IteratorStateMachineAttribute), false) ||
                targetMethod.IsDefined(typeof(AsyncIteratorStateMachineAttribute), false))
                throw new NotSupportedException(GetType().Name + " cannot advise the iterator " + name +
                                                ": it runs after the call returns, outside the scope.");
        }

        public object Invoke(IMethodInvocation invocation)
            => MethodScope.For(invocation.Method.ReturnType).Run(this, invocation);

        /// <summary>The pointcut proper: usually an attribute on <paramref name="targetMethod"/>.</summary>
        protected abstract bool Applies(MethodInfo targetMethod);

        /// <summary>Opens the scope of one call.</summary>
        protected abstract IDisposable Open(IMethodInvocation invocation);

        /// <summary>
        /// Called once when the call ends, before the scope is disposed:
        /// <paramref name="error"/> is null when the method returned normally.
        /// The default does nothing; override it when the advice has to commit
        /// or roll back. When the method itself failed, its exception stays
        /// the one the caller sees: a failure thrown here is attached to it
        /// (<c>Exception.Data["UniSpring.Scope.CompletionFailure"]</c>).
        /// </summary>
        protected virtual void Complete(IDisposable scope, Exception error)
        {
        }

        internal IDisposable OpenFor(IMethodInvocation invocation)
            => Open(invocation) ?? throw new InvalidOperationException(
                GetType().FullName + " opened no scope for " + invocation.Method.Name + ".");

        internal void CompleteFor(IDisposable scope, Exception error)
        {
            try
            {
                Complete(scope, error);
            }
            catch (Exception cleanup) when (error != null)
            {
                error.Data["UniSpring.Scope.CompletionFailure"] = cleanup.ToString();
            }
        }

        /// <summary>Disposes the scope; a failure never hides the exception the call already has.</summary>
        internal static void DisposeFor(IDisposable scope, Exception error)
        {
            try
            {
                scope.Dispose();
            }
            catch (Exception cleanup) when (error != null)
            {
                error.Data["UniSpring.Scope.DisposeFailure"] = cleanup.ToString();
            }
        }
    }

    /// <summary>How a scope spans a call, by the method's return type; one per return type.</summary>
    internal abstract class MethodScope
    {
        private static readonly ConcurrentDictionary<Type, MethodScope> s_ByReturnType =
            new ConcurrentDictionary<Type, MethodScope>();

        // A preserved generated caller forces the closed Task scope adapter into the player.
        internal static void Keep<T>()
        {
            var scope = new Awaited<T>();
            if (scope == null)
                throw new InvalidOperationException();
        }

        public static MethodScope For(Type returnType) => s_ByReturnType.GetOrAdd(returnType, Create);

        public abstract object Run(ScopeInterceptor interceptor, IMethodInvocation invocation);

        /// <remarks>
        /// The DI core cannot take its own strategies from the container it is building, so the two shapes (a call
        /// that ends when it returns, a call that ends with its task) are chosen here, once per return type.
        /// </remarks>
        private static MethodScope Create(Type returnType)
        {
            if (typeof(Task).IsAssignableFrom(returnType))
                return CreateAwaited(returnType);
            if (returnType.GetMethod("GetAwaiter", Type.EmptyTypes) != null)
                throw new NotSupportedException(
                    "UniSpring DI scope advice supports methods that return a value, Task or Task<T>; " +
                    returnType.FullName + " would close the scope before the work it covers.");
            return new Synchronous();
        }

        private static MethodScope CreateAwaited(Type returnType)
        {
            if (returnType != typeof(Task) && (!returnType.IsGenericType || returnType.GetGenericTypeDefinition() != typeof(Task<>)))
                throw new NotSupportedException("Scope advice requires Task or Task<T>, not a Task subclass: " + returnType);
            var result = returnType.IsGenericType ? returnType.GetGenericArguments()[0] : typeof(object);
            return (MethodScope)Activator.CreateInstance(typeof(Awaited<>).MakeGenericType(result));
        }

        private sealed class Synchronous : MethodScope
        {
            public override object Run(ScopeInterceptor interceptor, IMethodInvocation invocation)
            {
                var scope = interceptor.OpenFor(invocation);
                Exception primary = null;
                try
                {
                    object result;
                    try
                    {
                        result = invocation.Proceed();
                        if (result != null && result.GetType() != invocation.Method.ReturnType && TaskOutcome.IsAwaitable(result.GetType()))
                            throw new InvalidOperationException("Synchronous scope received an awaitable result: " + invocation.TargetMethod);
                    }
                    catch (Exception exception)
                    {
                        interceptor.CompleteFor(scope, exception);
                        throw;
                    }

                    interceptor.CompleteFor(scope, null);
                    return result;
                }
                catch (Exception exception)
                {
                    primary = exception;
                    throw;
                }
                finally
                {
                    ScopeInterceptor.DisposeFor(scope, primary);
                }
            }
        }

        /// <summary>A plain <see cref="Task"/> runs as <c>Task&lt;object&gt;</c>, which is a Task too.</summary>
        private sealed class Awaited<TResult> : MethodScope
        {
            public override object Run(ScopeInterceptor interceptor, IMethodInvocation invocation)
            {
                var completion = TaskOutcome.Completion<TResult>();
                _ = RunAsync(interceptor, invocation, completion);
                return completion.Task;
            }

            // The async runner isolates AsyncLocal changes; its own Task is never the public result.
            private static async Task RunAsync(ScopeInterceptor interceptor, IMethodInvocation invocation,
                TaskCompletionSource<TResult> completion)
            {
                IDisposable scope = null;
                Task task = null;
                TResult result = default;
                Exception primary = null;
                try
                {
                    scope = interceptor.OpenFor(invocation);
                    try
                    {
                        task = invocation.Proceed() as Task ?? throw new InvalidOperationException(
                            invocation.TargetMethod.Name + " returned no task.");
                        await task.ConfigureAwait(false);
                        result = task is Task<TResult> typed ? typed.Result : default;
                    }
                    catch (Exception exception) { primary = exception; }
                    interceptor.CompleteFor(scope, primary);
                }
                catch (Exception exception) { primary = primary ?? exception; }
                finally
                {
                    if (scope != null)
                    {
                        try { ScopeInterceptor.DisposeFor(scope, primary); }
                        catch (Exception exception) { primary = primary ?? exception; }
                    }
                }
                TaskOutcome.Publish(completion, task, result, primary);
            }
        }
    }
}
