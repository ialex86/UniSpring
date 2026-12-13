using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ShopExample;
using UniSpring.Background;
using UniSpring.Caching;
using UniSpring.Data;
using UniSpring.DependencyInjection;
using UniSpring.Logging.Dto;
using UniSpring.Logging.Integration;
using UniSpring.Logging.Services;
using UniSpring.Transactions;
using Unity.Jobs;

namespace UniSpringSmoke
{
    [Catalog("Shop/Items")]
    public interface IByPrice : ICatalog<ShopItem>
    {
        IReadOnlyList<ShopItem> FindByPrice(int price);
    }

    [ComponentFamily]
    public abstract class PlayerExtension { }

    public sealed class Listener : PlayerExtension, IAutowireListener
    {
        public int Injections;
        public void Autowired(object target)
        {
            if (target is SmokeRunner) Injections++;
        }
    }

    public sealed class ManualTicks : ITickable
    {
        public int Count;
        public void Tick(float deltaTime) => Count++;
    }

    [Component, Profile("BoundaryTest")]
    public sealed class CrossModule
    {
        public CrossModule(SmokeOther dependency) { }
    }

    [Component]
    public sealed class TinyCache : MemoryCache
    {
        public TinyCache() : base("tiny", 2) { }
    }

    [Repository]
    public interface IRecovery : IRepository<Wallet> { }

    [Serializable]
    public sealed class Stamp
    {
        public int version;
        public string value;
        public int Version => version;
    }

    [Repository]
    public interface IStamps : IRepository<Stamp>
    {
        int CountByVersion(int version);
        bool ExistsByVersion(int version);
        int DeleteByVersion(int version);
    }

    [Migration(1)]
    public sealed class Seed : IMigration
    {
        public void Run(IMigrationStore store)
        {
            if (store.Load<Stamp>(nameof(Stamp), "seed") == null)
                store.Save(nameof(Stamp), "seed", new Stamp { version = 1, value = "original" });
        }
    }

    [Migration(2)]
    public sealed class Upgrade : IMigration
    {
        public int Runs;

        public void Run(IMigrationStore store)
        {
            Runs++;
            var stamp = store.Load<Stamp>(nameof(Stamp), "seed");
            if (stamp.version == 2) return;
            if (stamp.version != 1) throw new InvalidOperationException("Unknown stamp");
            stamp.version = 2;
            store.Save(nameof(Stamp), "seed", stamp);
        }
    }

    [Component, AfterCommit]
    public sealed class Receipt : IEventListener<ItemPurchased>
    {
        public int Count;
        public void On(ItemPurchased evt) => Count++;
    }

    [LogSinkService("probe")]
    public sealed class PlayerSink : ILogSink
    {
        public bool Seen;
        public void Write(LogEntry entry)
        {
            if (Equals(entry.Message, "player-log-probe")) Seen = true;
        }
    }

    public interface IChoice { }
    [Component, Profile("Player"), Primary]
    public sealed class Selected : IChoice { }
    [Component, Profile("!Editor")]
    public sealed class Alternative : IChoice { }
    [Component, Profile("Editor")]
    public sealed class Excluded : IChoice { }

    [Component, Lifetime(BeanLifetime.Transient)]
    public sealed class PerCall { }

    [Component, Lifetime(BeanLifetime.Scene)]
    public sealed class PerScene : IDisposable
    {
        [Autowired] private IChoice Choice { get; set; }
        [Autowired] private IReadOnlyList<IChoice> Choices { get; set; }
        public int Ready;
        public int Disposals;

        [PostConstruct]
        private void Initialize()
        {
            if (Choice is Selected && Choices.Count == 2) Ready++;
        }

        public void Dispose() => Disposals++;
    }

    public sealed class AuditAttribute : Attribute { }

    [Component]
    public sealed class Audit : IMethodInterceptor
    {
        public int Calls;
        public bool Matches(MethodInfo method) => method.IsDefined(typeof(AuditAttribute), false);
        public object Invoke(IMethodInvocation invocation)
        {
            Calls++;
            return invocation.Proceed();
        }
    }

    public interface IPrices
    {
        int Quote(string id);
        Task<int> Next(int key);
        Pending<SmokeOther> Fetch(int key);
        void Evict(string id);
    }

    [Service]
    public sealed class Prices : IPrices
    {
        private readonly IShopCatalog m_Catalog;
        private int m_Quotes, m_Tasks, m_Fetches;
        public Prices(IShopCatalog catalog) => m_Catalog = catalog;

        [Audit, Cacheable("quotes")]
        public int Quote(string id) => m_Catalog.Find(id).price + m_Quotes++;

        [CacheEvict("quotes")]
        public void Evict(string id) { }

        [Cacheable("tasks", Sync = true)]
        public Task<int> Next(int key) => Task.FromResult(++m_Tasks);

        [Cacheable("pending", Sync = true), Async(Queue = "prices"), Transactional]
        public Pending<SmokeOther> Fetch(int key)
        {
            if (!TransactionSynchronization.IsActive) throw new InvalidOperationException("Missing transaction");
            return Pending.Of(new SmokeOther { Value = Interlocked.Increment(ref m_Fetches) });
        }
    }

    public sealed class Buffer
    {
        public readonly int[] Values = new int[8];
        public int ThreadId;
    }

    [Component, Background]
    public sealed class Round : IBackground<Buffer, Buffer>, IBackgroundReleased, IBackgroundBuffers<Buffer, Buffer>, IBackgroundPace
    {
        private readonly IBackgroundParallel m_Parallel;
        private int m_Owner;
        public bool Applied, Released;
        public Round(IBackgroundParallel parallel) => m_Parallel = parallel;
        public float Every => 0;
        public Buffer CreateInput() => new Buffer();
        public Buffer CreateOutput() => new Buffer();

        public bool Gather(Buffer input)
        {
            if (m_Owner != 0) return false;
            m_Owner = input.ThreadId = Thread.CurrentThread.ManagedThreadId;
            return true;
        }

        public void Compute(Buffer input, Buffer output)
        {
            output.ThreadId = Thread.CurrentThread.ManagedThreadId;
            m_Parallel.For(8, 1, (i, worker) => output.Values[i] = i + input.ThreadId);
        }

        public void Apply(Buffer output)
        {
            Applied = Thread.CurrentThread.ManagedThreadId == m_Owner && output.ThreadId != m_Owner;
            for (int i = 0; i < 8; i++) Applied &= output.Values[i] == i + m_Owner;
        }

        public void OnReleased() => Released = true;
    }

    [Component, Background(Chunk = 1)]
    public sealed class Elements : IBackgroundEach<Buffer, Buffer, object>
    {
        public bool Applied;
        public bool Gather(Buffer input) => !Applied;
        public int Count(Buffer input, Buffer output) => output.Values.Length;
        public object CreateWorker() => new object();
        public void Compute(Buffer input, Buffer output, int index, object worker) => output.Values[index] = index + 1;
        public void Apply(Buffer output, RoundReport report)
        {
            Applied = true;
            for (int i = 0; i < 8; i++) Applied &= !report.Failed(i) && output.Values[i] == i + 1;
        }
    }

    [Component, Background]
    public sealed class JobRound : IBackgroundJob, IBackgroundReleased
    {
        private struct Work : IJob
        {
            public Unity.Collections.NativeArray<int> Result;
            public void Execute() => Result[0] = 42;
        }

        private Work m_Work;
        public bool Applied;
        public bool Gather() => !Applied;
        public JobHandle Schedule()
        {
            m_Work.Result = new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Persistent);
            return m_Work.Schedule();
        }
        public void Apply()
        {
            Applied = m_Work.Result[0] == 42;
            m_Work.Result.Dispose();
        }
        public void OnReleased()
        {
            if (m_Work.Result.IsCreated) m_Work.Result.Dispose();
        }
    }
}
