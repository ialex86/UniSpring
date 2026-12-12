using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UniSpring.Background;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using UnityEngine.Scripting;

namespace UniSpring.Caching
{
    /// <summary>What the caching advice needs to know about a method's return type.</summary>
    internal abstract class CacheShape
    {
        private static readonly ConcurrentDictionary<Type, CacheShape> s_Shapes = new ConcurrentDictionary<Type, CacheShape>();

        internal static CacheShape For(Type returned) => s_Shapes.GetOrAdd(returned, Create);

        private static CacheShape Create(Type returned)
        {
            if (returned == typeof(void))
                return new VoidShape();
            if (returned == typeof(Task))
                return new PlainTaskShape();
            if (returned.IsGenericType && returned.GetGenericTypeDefinition() == typeof(Task<>))
                return (CacheShape)Activator.CreateInstance(typeof(TaskShape<>).MakeGenericType(returned.GetGenericArguments()), true);
            if (returned.IsGenericType && returned.GetGenericTypeDefinition() == typeof(Pending<>))
                return (CacheShape)Activator.CreateInstance(typeof(PendingShape<>).MakeGenericType(returned.GetGenericArguments()), true);
            // another awaitable (ValueTask, Awaitable, UniTask) or an iterator ends later than it returns: storing it
            // at once would keep its failure, or hand out a used-up awaitable again
            if (typeof(Task).IsAssignableFrom(returned) || TaskOutcome.IsAwaitable(returned) ||
                typeof(System.Collections.IEnumerator).IsAssignableFrom(returned))
                return new RefusedShape(returned);
            return new ValueShape(returned);
        }

        /// <summary>A result can be stored: false for void and a plain Task.</summary>
        internal abstract bool HasResult { get; }

        /// <summary>Why the caching advice cannot advise a method returning this; null when it can.</summary>
        internal virtual string Refusal => null;

        /// <summary>The method returns a task or a pending result: the value comes later.</summary>
        internal abstract bool Deferred { get; }

        /// <summary>What the caller gets for a stored value.</summary>
        internal abstract object Hit(object value, string cacheName, BackgroundShared shared);

        /// <summary>
        /// Calls <paramref name="ended"/> once the call ends (value and true on success, null and false otherwise) and
        /// returns what the caller gets. <paramref name="ended"/> may run on another thread, or before this returns.
        /// </summary>
        internal abstract object Watch(object returned, Action<object, bool> ended);

        /// <summary>What one more caller of a running deferred call gets.</summary>
        internal virtual object Join(object running) => throw new NotSupportedException();

        /// <summary>The cache holds the shared work itself: its failure reaches the callers through what they joined.</summary>
        internal virtual void Own(object running) { }

        internal static InvalidCastException Mismatch(object value, Type wanted, string cacheName)
            => new InvalidCastException("UniSpring Caching: cache '" + cacheName + "' holds a " + (value?.GetType().FullName ?? "null") +
                " under this key, but the method returns " + wanted.FullName + ". Methods that share a cache must agree on what they store.");

        private sealed class VoidShape : CacheShape
        {
            internal override bool HasResult => false;
            internal override bool Deferred => false;
            internal override object Hit(object value, string cacheName, BackgroundShared shared) => throw new NotSupportedException();
            internal override object Watch(object returned, Action<object, bool> ended)
            {
                ended(null, true);
                return returned;
            }
        }

        private sealed class ValueShape : CacheShape
        {
            private readonly Type m_Type;
            internal ValueShape(Type type) { m_Type = type; }
            internal override bool HasResult => true;
            internal override bool Deferred => false;
            internal override object Hit(object value, string cacheName, BackgroundShared shared)
                => m_Type.IsInstanceOfType(value) ? value : throw Mismatch(value, m_Type, cacheName);
            internal override object Watch(object returned, Action<object, bool> ended)
            {
                ended(returned, true);
                return returned;
            }
        }

        private sealed class PlainTaskShape : CacheShape
        {
            internal override bool HasResult => false;
            internal override bool Deferred => true;
            internal override object Hit(object value, string cacheName, BackgroundShared shared) => throw new NotSupportedException();
            internal override object Watch(object returned, Action<object, bool> ended)
            {
                var task = (Task)returned;
                if (task == null)
                {
                    ended(null, false);
                    return null;
                }
                task.ContinueWith(done => ended(null, done.Status == TaskStatus.RanToCompletion),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            }
        }

        internal sealed class TaskShape<T> : CacheShape
        {
            internal override bool HasResult => true;
            internal override bool Deferred => true;
            internal override object Hit(object value, string cacheName, BackgroundShared shared)
                => value is T typed ? Task.FromResult(typed) : throw Mismatch(value, typeof(T), cacheName);
            internal override object Watch(object returned, Action<object, bool> ended)
            {
                var task = (Task<T>)returned;
                if (task == null)
                {
                    ended(null, false);
                    return null;
                }
                task.ContinueWith(done =>
                    {
                        var ok = done.Status == TaskStatus.RanToCompletion;
                        ended(ok ? (object)done.Result : null, ok);
                    },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            }
            internal override object Join(object running) => running;
        }

        internal sealed class PendingShape<T> : CacheShape where T : class
        {
            internal override bool HasResult => true;
            internal override bool Deferred => true;
            // delivered by the scheduler on the main thread, as a miss is: never inside Then, never after a stop
            internal override object Hit(object value, string cacheName, BackgroundShared shared)
                => value is T typed ? Pending<T>.Completed(shared, typed) : throw Mismatch(value, typeof(T), cacheName);
            internal override object Watch(object returned, Action<object, bool> ended)
            {
                var pending = (Pending<T>)returned;
                if (pending == null)
                {
                    ended(null, false);
                    return null;
                }
                pending.WhenEnded((value, ok) => ended(value, ok));
                return pending;
            }
            internal override object Join(object running) => ((Pending<T>)running).Share();

            internal override void Own(object running) => ((Pending<T>)running)?.MarkObserved();
        }

        private sealed class RefusedShape : CacheShape
        {
            private readonly Type m_Type;
            internal RefusedShape(Type type) { m_Type = type; }
            internal override bool HasResult => false;
            internal override bool Deferred => false;
            internal override string Refusal => m_Type.FullName + " ends after the call returns; only Task, Task<T> and Pending<T> are awaited";
            internal override object Hit(object value, string cacheName, BackgroundShared shared) => throw new NotSupportedException();
            internal override object Watch(object returned, Action<object, bool> ended) => throw new NotSupportedException();
        }
    }

    /// <summary>Checks shared by both caching advices.</summary>
    internal static class CacheMethods
    {
        internal static void Validate(MethodInfo method, string cacheName, string what)
        {
            var refusal = CacheShape.For(method.ReturnType).Refusal;
            if (refusal != null)
                throw new NotSupportedException("UniSpring Caching: " + what + " cannot advise " + Describe(method) + ": " + refusal + ".");
            if (string.IsNullOrWhiteSpace(cacheName))
                throw new ArgumentException("UniSpring Caching: " + what + " needs a cache name: " + Describe(method));
            if (method.ContainsGenericParameters)
                throw new NotSupportedException("UniSpring Caching: " + what + " cannot advise a generic method: " + Describe(method));
            if (method.GetParameters().Any(parameter => parameter.ParameterType.IsByRef))
                throw new NotSupportedException("UniSpring Caching: " + what + " cannot advise ref/out parameters: " + Describe(method));
        }

        /// <summary>The named arguments, or all but a CancellationToken when none are named.</summary>
        internal static ArgumentKey Key(MethodInfo method, string key, string[] keys)
        {
            if (key != null || keys != null)
                return new ArgumentKey(method, key, keys);
            var names = method.GetParameters()
                .Where(parameter => parameter.ParameterType != typeof(CancellationToken))
                .Select(parameter => parameter.Name)
                .ToArray();
            return names.Length == 0 ? new ArgumentKey(method, null) : new ArgumentKey(method, null, names);
        }

        internal static string Describe(MethodInfo method) => method.DeclaringType?.FullName + "." + method.Name;
    }

    /// <summary>Referenced by generated player code: compiles the caching adapter of a <c>Task&lt;T&gt;</c> method for IL2CPP.</summary>
    [Preserve]
    public sealed class CacheTaskAotHint<T>
    {
        [Preserve]
        public CacheTaskAotHint(object unused)
        {
            if (unused != null)
                _ = new CacheShape.TaskShape<T>();
        }
    }

    /// <summary>Referenced by generated player code: compiles the caching adapter of a <c>Pending&lt;T&gt;</c> method for IL2CPP.</summary>
    [Preserve]
    public sealed class CachePendingAotHint<T> where T : class
    {
        [Preserve]
        public CachePendingAotHint(object unused)
        {
            if (unused != null)
                _ = new CacheShape.PendingShape<T>();
        }
    }
}
