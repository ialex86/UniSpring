using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UniSpring.DependencyInjection;
using UniSpring.Background;
using UniSpring.Transactions;

namespace UniSpringSmoke
{
    public sealed class SmokeResult { public string Value; }

    public interface IAsyncSmoke
    {
        Pending<SmokeResult> Build(string value);
        Pending<SmokeOther> Other();
        Pending<SmokeResult> Fail();
        Pending<SmokeResult> Throw();
    }

    [Service]
    public sealed class AsyncSmoke : IAsyncSmoke
    {
        [Async]
        [Transactional]
        public Pending<SmokeResult> Build(string value) => Pending.Of(new SmokeResult { Value = value });

        [Async]
        public Pending<SmokeOther> Other() => Pending.Of(new SmokeOther { Value = 42 });

        [Async]
        public Pending<SmokeResult> Fail() => Pending.Failed<SmokeResult>(new InvalidOperationException("expected smoke failure"));

        [Async]
        [Transactional(RollbackOnError = true)]
        public Pending<SmokeResult> Throw() => throw new InvalidOperationException("expected transactional failure");
    }

    public interface ITaskSmoke
    {
        Task<int> Compute(string key, Task gate);
        Task<SmokeOther> OnMain();
        Task Plain();
        Task Faulted(Task gate);
    }

    [Service]
    public sealed class TaskSmoke : ITaskSmoke
    {
        [SingleFlight(Key = "key")]
        [Synchronized(Key = "key")]
        [Transactional(RollbackOnError = true)]
        public async Task<int> Compute(string key, Task gate)
        {
            if (!TransactionSynchronization.IsActive)
                throw new InvalidOperationException("transaction missing");
            await gate.ConfigureAwait(false);
            if (!TransactionSynchronization.IsActive)
                throw new InvalidOperationException("transaction closed early");
            return 42;
        }

        [MainThread]
        public Task<SmokeOther> OnMain() => Task.FromResult(new SmokeOther { Value = Thread.CurrentThread.ManagedThreadId });

        [Synchronized]
        public Task Plain() => Task.CompletedTask;

        [SingleFlight]
        [Synchronized]
        [MainThread(AlwaysQueue = true)]
        [Transactional]
        public Task Faulted(Task gate) => gate;
    }

    public enum SmokeKind
    {
        Alpha,
        Beta
    }

    public interface ISmokeStrategy : IKeyedStrategy<SmokeKind>
    {
        string Name { get; }
    }

    [Strategy]
    public sealed class AlphaStrategy : ISmokeStrategy
    {
        public IEnumerable<SmokeKind> Keys
        {
            get { yield return SmokeKind.Alpha; }
        }

        public string Name => "alpha";
    }

    [Strategy]
    public sealed class BetaStrategy : ISmokeStrategy
    {
        public IEnumerable<SmokeKind> Keys
        {
            get { yield return SmokeKind.Beta; }
        }

        public string Name => "beta";
    }

    [Component]
    public sealed class SmokeCounters
    {
        public int Ticks;
        public int Starts;
        public string Strategy;
    }

    [Component]
    public sealed class SmokeTicker : ITickable, ILifecycle
    {
        private readonly SmokeCounters m_Counters;

        // A registry keyed by an enum, injected: IL2CPP compiles its constructor only through the generated hint.
        public SmokeTicker(SmokeCounters counters, StrategyRegistry<SmokeKind, ISmokeStrategy> strategies)
        {
            m_Counters = counters;
            m_Counters.Strategy = strategies.Require(SmokeKind.Alpha).Name;
        }

        public void Tick(float deltaTime) => m_Counters.Ticks++;

        public void Start() => m_Counters.Starts++;

        public void Stop()
        {
        }
    }
}
