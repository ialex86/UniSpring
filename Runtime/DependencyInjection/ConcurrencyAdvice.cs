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
        public string[] Keys { get; set; }
        public int TimeoutMilliseconds { get; set; } = -1;
    }

    /// <summary>Shares overlapping calls of the same method on the same bean with the same named argument.
    /// All other arguments must be equivalent for that key. A caller token cancels only its wait; the producer receives the container lifetime token.</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true)]
    public sealed class SingleFlightAttribute : Attribute
    {
        public string Key { get; set; }
        public string[] Keys { get; set; }
    }

    internal sealed class ArgumentKey
    {
        private static readonly object s_NoKey = new object();
        private static readonly object s_NullKey = new object();
        private readonly int[] m_Indices;
        private readonly int m_Cancellation;

        public ArgumentKey(MethodInfo method, string key, string[] keys = null)
        {
            if (key != null && keys != null)
                throw new ArgumentException("Specify Key or Keys, not both: " + method);
            var names = keys ?? (key == null ? Array.Empty<string>() : new[] { key });
            if (keys != null && keys.Length == 0)
                throw new ArgumentException("Keys must not be empty: " + method);
            m_Indices = new int[names.Length];
            for (var i = 0; i < names.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(names[i]) || Array.IndexOf(names, names[i]) != i)
                    throw new ArgumentException("Invalid or duplicate concurrency key: " + method);
                m_Indices[i] = -1;
            }
            m_Cancellation = -1;
            var parameters = method.GetParameters();
            for (var index = 0; index < parameters.Length; index++)
            {
                for (var i = 0; i < names.Length; i++)
                    if (parameters[index].Name == names[i])
                        m_Indices[i] = index;
                if (parameters[index].ParameterType == typeof(CancellationToken))
                {
                    if (m_Cancellation >= 0)
                        throw new NotSupportedException("Only one CancellationToken parameter is supported: " + method);
                    m_Cancellation = index;
                }
            }
            foreach (var index in m_Indices)
                if (index < 0 || parameters[index].ParameterType == typeof(CancellationToken))
                    throw new ArgumentException("Unknown key parameter or CancellationToken key: " + method);
        }

        public object Get(IMethodInvocation invocation)
        {
            if (m_Indices.Length == 0) return s_NoKey;
            if (m_Indices.Length == 1) return invocation.Arguments[m_Indices[0]] ?? s_NullKey;
            var values = new object[m_Indices.Length];
            for (var i = 0; i < values.Length; i++) values[i] = invocation.Arguments[m_Indices[i]];
            return new CompositeKey(values);
        }

        private sealed class CompositeKey : IEquatable<CompositeKey>
        {
            private readonly object[] m_Values;
            public CompositeKey(object[] values) => m_Values = values;
            public bool Equals(CompositeKey other)
            {
                if (other == null || other.m_Values.Length != m_Values.Length) return false;
                for (var i = 0; i < m_Values.Length; i++)
                    if (!Equals(m_Values[i], other.m_Values[i])) return false;
                return true;
            }
            public override bool Equals(object obj) => Equals(obj as CompositeKey);
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    foreach (var value in m_Values) hash = hash * 31 + (value?.GetHashCode() ?? 0);
                    return hash;
                }
            }
            public override string ToString() => string.Join(", ", m_Values);
        }

        public CancellationToken Cancellation(IMethodInvocation invocation) => m_Cancellation < 0 ? default :
            (CancellationToken)invocation.Arguments[m_Cancellation];

        public void SetCancellation(IMethodInvocation invocation, CancellationToken token)
        {
            if (m_Cancellation >= 0) invocation.Arguments[m_Cancellation] = token;
        }

        internal static string PartialKeyWarning(MethodInfo method, string key, string[] keys)
        {
            _ = new ArgumentKey(method, key, keys);
            var names = keys ?? (key == null ? Array.Empty<string>() : new[] { key });
            foreach (var parameter in method.GetParameters())
                if (parameter.ParameterType != typeof(CancellationToken) && Array.IndexOf(names, parameter.Name) < 0)
                    return "SingleFlight ignores argument(s) on " + method.DeclaringType.FullName + "." + method.Name +
                        "; equal keys must mean identical work. Use Synchronized if every call must execute.";
            return null;
        }
    }

    public interface IConcurrencyDiagnostics
    {
        LockSnapshot<string>[] SynchronizedLocks();
    }

    // Weak bean ownership: transient or scene targets are not kept alive by advice caches.
    [Component]
    [Order(-8000)]
    internal sealed class SynchronizedInterceptor : TaskInterceptor, ILifecycle, IConcurrencyDiagnostics
    {
        private readonly ConcurrentDictionary<MethodInfo, ArgumentKey> m_Plans = new ConcurrentDictionary<MethodInfo, ArgumentKey>();
        private readonly KeyedLock<IdentityKey> m_Locks = new KeyedLock<IdentityKey>();
        protected override bool Applies(MethodInfo method) => method.IsDefined(typeof(SynchronizedAttribute), true);
        protected override void Validate(MethodInfo method) => m_Plans.GetOrAdd(method, Plan);
        private static ArgumentKey Plan(MethodInfo method)
        {
            var attribute = method.GetCustomAttribute<SynchronizedAttribute>(true);
            if (attribute.TimeoutMilliseconds < -1) throw new ArgumentOutOfRangeException(nameof(attribute.TimeoutMilliseconds));
            return new ArgumentKey(method, attribute.Key, attribute.Keys);
        }

        protected override Task<T> Run<T>(IMethodInvocation invocation, Func<Task<T>> proceed)
        {
            var completion = TaskOutcome.Completion<T>();
            _ = RunCore(invocation, proceed, completion);
            return completion.Task;
        }

        private async Task RunCore<T>(IMethodInvocation invocation, Func<Task<T>> proceed, TaskCompletionSource<T> completion)
        {
            Task<T> task = null;
            T result = default;
            Exception error = null;
            try
            {
                var plan = m_Plans.GetOrAdd(invocation.TargetMethod, Plan);
                var key = new IdentityKey(invocation.Target, plan.Get(invocation));
                if (CoordinationFlow.Contains(this, held => held is IdentityKey existing && existing.Equals(key)))
                    throw new InvalidOperationException("Recursive synchronized acquisition: " + invocation.TargetMethod);
                var timeout = invocation.TargetMethod.GetCustomAttribute<SynchronizedAttribute>(true).TimeoutMilliseconds;
                // Preserve the caller's synchronization context for entry into the method.
                using (await m_Locks.AcquireAsync(key, plan.Cancellation(invocation), timeout))
                {
                    plan.Cancellation(invocation).ThrowIfCancellationRequested();
                    using (CoordinationFlow.Enter(this, key))
                    {
                        task = proceed() ?? throw new InvalidOperationException("The method returned no task.");
                        result = await task.ConfigureAwait(false);
                    }
                }
            }
            catch (Exception failure) { error = failure; }
            TaskOutcome.Publish(completion, task, result, error);
        }

        internal static void Keep<T>() => _ = new SynchronizedInterceptor().Run<T>(null, null);

        public void Start() { }
        public void Stop() => m_Locks.Dispose();

        public LockSnapshot<string>[] SynchronizedLocks()
        {
            var snapshot = m_Locks.Snapshot();
            var result = new LockSnapshot<string>[snapshot.Length];
            for (var i = 0; i < result.Length; i++)
            {
                var item = snapshot[i];
                result[i] = new LockSnapshot<string>(item.Key.ToString(), item.Held, item.OwnerThread,
                    item.Waiting, item.HeldMilliseconds, item.OldestWaitMilliseconds);
            }
            return result;
        }

        private readonly struct IdentityKey : IEquatable<IdentityKey>
        {
            private readonly object m_Target;
            private readonly object m_Key;
            public IdentityKey(object target, object key) { m_Target = target; m_Key = key; }
            public bool Equals(IdentityKey other) => ReferenceEquals(m_Target, other.m_Target) && Equals(m_Key, other.m_Key);
            public override bool Equals(object obj) => obj is IdentityKey other && Equals(other);
            public override int GetHashCode() => unchecked(RuntimeHelpers.GetHashCode(m_Target) * 397 ^ m_Key.GetHashCode());
            public override string ToString() => m_Target.GetType().FullName + "#" + RuntimeHelpers.GetHashCode(m_Target) + ":" + m_Key;
        }
    }

    [Component]
    [Order(-8500)] // Share the whole call, including waiting for a synchronized key and the transaction.
    internal sealed class SingleFlightInterceptor : TaskInterceptor, ILifecycle
    {
        private readonly ConcurrentDictionary<MethodInfo, ArgumentKey> m_Plans = new ConcurrentDictionary<MethodInfo, ArgumentKey>();
        private readonly ConditionalWeakTable<object, ConcurrentDictionary<MethodInfo, object>> m_Beans =
            new ConditionalWeakTable<object, ConcurrentDictionary<MethodInfo, object>>();
        private readonly object m_LifecycleGate = new object();
        private readonly CancellationTokenSource m_Stop = new CancellationTokenSource();
        private bool m_Stopped, m_Cancelled;
        private int m_Producers;
        protected override bool Applies(MethodInfo method) => method.IsDefined(typeof(SingleFlightAttribute), true);
        protected override void Validate(MethodInfo method) => m_Plans.GetOrAdd(method, Plan);
        private static ArgumentKey Plan(MethodInfo method)
        {
            var attribute = method.GetCustomAttribute<SingleFlightAttribute>(true);
            return new ArgumentKey(method, attribute.Key, attribute.Keys);
        }

        protected override Task<T> Run<T>(IMethodInvocation invocation, Func<Task<T>> proceed)
        {
            lock (m_LifecycleGate)
                if (m_Stopped) throw new ObjectDisposedException(nameof(SingleFlightInterceptor));
            var plan = m_Plans.GetOrAdd(invocation.TargetMethod, Plan);
            var caller = plan.Cancellation(invocation);
            var calls = m_Beans.GetValue(invocation.Target, _ => new ConcurrentDictionary<MethodInfo, object>());
            var flight = (SingleFlight<object, T>)calls.GetOrAdd(invocation.TargetMethod, _ => new SingleFlight<object, T>());
            return flight.Run(plan.Get(invocation), () => Produce(invocation, plan, proceed), caller);
        }

        internal static void Keep<T>() => new SingleFlightInterceptor().Run<T>(null, null);

        private Task<T> Produce<T>(IMethodInvocation invocation, ArgumentKey plan, Func<Task<T>> proceed)
        {
            CancellationToken token;
            lock (m_LifecycleGate)
            {
                if (m_Stopped) return Task.FromCanceled<T>(new CancellationToken(true));
                token = m_Stop.Token;
                m_Producers++;
            }
            var completion = TaskOutcome.Completion<T>();
            _ = ProduceCore(invocation, plan, proceed, token, completion);
            return completion.Task;
        }

        private async Task ProduceCore<T>(IMethodInvocation invocation, ArgumentKey plan, Func<Task<T>> proceed,
            CancellationToken token, TaskCompletionSource<T> completion)
        {
            Task<T> task = null;
            T value = default;
            Exception error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                plan.SetCancellation(invocation, token);
                task = proceed() ?? throw new InvalidOperationException("The method returned no task.");
                value = await task.ConfigureAwait(false);
            }
            catch (Exception failure) { error = failure; }
            finally
            {
                lock (m_LifecycleGate)
                    if (--m_Producers == 0 && m_Cancelled) m_Stop.Dispose();
            }
            TaskOutcome.Publish(completion, task, value, error);
        }

        public void Start() { }
        public void Stop()
        {
            lock (m_LifecycleGate)
            {
                if (m_Stopped) return;
                m_Stopped = true;
            }
            try { m_Stop.Cancel(); }
            finally
            {
                lock (m_LifecycleGate)
                {
                    m_Cancelled = true;
                    if (m_Producers == 0) m_Stop.Dispose();
                }
            }
        }
    }
}
