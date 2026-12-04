using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace UniSpring.DependencyInjection
{
    /// <summary>Serializes Task methods on a bean by the named argument (or the shared unkeyed group when null).
    /// Acquisition precedes transaction advice. Keys are shared across methods of the same bean.
    /// No blocking or implicit thread switch. Do not recursively acquire the same key.</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true)]
    public sealed class SynchronizedAttribute : Attribute
    {
        public string Key { get; set; }
    }

    /// <summary>Shares overlapping calls of the same method on the same bean with the same named argument.
    /// All other arguments must be equivalent for that key. Not a cache; first caller owns cancellation.</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true)]
    public sealed class SingleFlightAttribute : Attribute
    {
        public string Key { get; set; }
    }

    internal sealed class ArgumentKey
    {
        private static readonly object s_NoKey = new object();
        private static readonly object s_NullKey = new object();
        private readonly int m_Index;
        private readonly int m_Cancellation;

        public ArgumentKey(MethodInfo method, string key)
        {
            m_Index = -1;
            m_Cancellation = -1;
            var parameters = method.GetParameters();
            for (var index = 0; index < parameters.Length; index++)
            {
                if (parameters[index].Name == key)
                    m_Index = index;
                if (parameters[index].ParameterType == typeof(CancellationToken))
                {
                    if (m_Cancellation >= 0)
                        throw new NotSupportedException("Only one CancellationToken parameter is supported: " + method);
                    m_Cancellation = index;
                }
            }
            if (key != null && m_Index < 0)
                throw new ArgumentException("No key parameter '" + key + "' on " + method);
            if (m_Index >= 0 && parameters[m_Index].ParameterType == typeof(CancellationToken))
                throw new ArgumentException("CancellationToken cannot be the concurrency key: " + method);
        }

        public object Get(IMethodInvocation invocation) => m_Index < 0 ? s_NoKey : invocation.Arguments[m_Index] ?? s_NullKey;
        public CancellationToken Cancellation(IMethodInvocation invocation) => m_Cancellation < 0 ? default :
            (CancellationToken)invocation.Arguments[m_Cancellation];
    }

    // Weak bean ownership: transient or scene targets are not kept alive by advice caches.
    [Component]
    [Order(-8000)]
    internal sealed class SynchronizedInterceptor : TaskInterceptor, ILifecycle
    {
        private readonly ConcurrentDictionary<MethodInfo, ArgumentKey> m_Plans = new ConcurrentDictionary<MethodInfo, ArgumentKey>();
        private readonly KeyedLock<IdentityKey> m_Locks = new KeyedLock<IdentityKey>();
        protected override bool Applies(MethodInfo method) => method.IsDefined(typeof(SynchronizedAttribute), true);
        protected override void Validate(MethodInfo method) => m_Plans.GetOrAdd(method, Plan);
        private static ArgumentKey Plan(MethodInfo method) => new ArgumentKey(method, method.GetCustomAttribute<SynchronizedAttribute>(true).Key);

        protected override async Task<T> Run<T>(IMethodInvocation invocation, Func<Task<T>> proceed)
        {
            var plan = m_Plans.GetOrAdd(invocation.TargetMethod, Plan);
            using (await m_Locks.AcquireAsync(new IdentityKey(invocation.Target, plan.Get(invocation)), plan.Cancellation(invocation)))
            {
                plan.Cancellation(invocation).ThrowIfCancellationRequested();
                return await proceed().ConfigureAwait(false);
            }
        }

        internal static void Keep<T>() => _ = new SynchronizedInterceptor().Run<T>(null, null);

        public void Start() { }
        public void Stop() => m_Locks.Dispose();

        private readonly struct IdentityKey : IEquatable<IdentityKey>
        {
            private readonly object m_Target;
            private readonly object m_Key;
            public IdentityKey(object target, object key) { m_Target = target; m_Key = key; }
            public bool Equals(IdentityKey other) => ReferenceEquals(m_Target, other.m_Target) && Equals(m_Key, other.m_Key);
            public override bool Equals(object obj) => obj is IdentityKey other && Equals(other);
            public override int GetHashCode() => unchecked(RuntimeHelpers.GetHashCode(m_Target) * 397 ^ m_Key.GetHashCode());
        }
    }

    [Component]
    [Order(-8500)] // Share the whole call, including waiting for a synchronized key and the transaction.
    internal sealed class SingleFlightInterceptor : TaskInterceptor, ILifecycle
    {
        private readonly ConcurrentDictionary<MethodInfo, ArgumentKey> m_Plans = new ConcurrentDictionary<MethodInfo, ArgumentKey>();
        private readonly ConditionalWeakTable<object, ConcurrentDictionary<MethodInfo, object>> m_Beans =
            new ConditionalWeakTable<object, ConcurrentDictionary<MethodInfo, object>>();
        private volatile bool m_Stopped;
        protected override bool Applies(MethodInfo method) => method.IsDefined(typeof(SingleFlightAttribute), true);
        protected override void Validate(MethodInfo method) => m_Plans.GetOrAdd(method, Plan);
        private static ArgumentKey Plan(MethodInfo method) => new ArgumentKey(method, method.GetCustomAttribute<SingleFlightAttribute>(true).Key);

        protected override Task<T> Run<T>(IMethodInvocation invocation, Func<Task<T>> proceed)
        {
            if (m_Stopped)
                throw new ObjectDisposedException(nameof(SingleFlightInterceptor));
            var plan = m_Plans.GetOrAdd(invocation.TargetMethod, Plan);
            var calls = m_Beans.GetValue(invocation.Target, _ => new ConcurrentDictionary<MethodInfo, object>());
            var flight = (SingleFlight<object, T>)calls.GetOrAdd(invocation.TargetMethod, _ => new SingleFlight<object, T>());
            return flight.Run(plan.Get(invocation), proceed);
        }

        internal static void Keep<T>() => new SingleFlightInterceptor().Run<T>(null, null);

        public void Start() { }
        public void Stop() => m_Stopped = true;
    }
}
