using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using ShopExample;
using UniSpring.Data;
using UniSpring.DependencyInjection;
using UniSpring.Background;
using UniSpring.Logging;
using UniSpring.Transactions;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UniSpringSmoke
{
    /// <summary>
    /// Runs in the IL2CPP player: exercises DI, generated proxies (transactions, repositories, catalog), events,
    /// ticks, lifecycle, a value-type strategy key and the file store, then quits with 0 when everything held.
    /// </summary>
    public sealed partial class SmokeRunner : AutowiredMonoBehaviour
    {
        private readonly List<string> m_Failures = new List<string>();
        [Autowired] private PerScene SceneBean { get; set; }
        private bool m_Injected;

        protected override void OnDependenciesInjected() => m_Injected = SceneBean?.Ready == 1;

        private IEnumerator Start()
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            Check("IL2CPP player", true);
#else
            Check("IL2CPP player", false);
#endif
            bool reopen = Array.IndexOf(Environment.GetCommandLineArgs(), "-reopen") >= 0;
            Check("migration version persisted", RuntimeContext.Get<Upgrade>().Runs == (reopen ? 0 : 1));
            var stamps = RuntimeContext.Get<IStamps>();
            Check("migration data and derived queries", stamps.Read("seed").Value?.value == "original" &&
                stamps.CountByVersion(2) == 1 && !stamps.ExistsByVersion(1));
            if (reopen)
            {
                CheckRecovery();
                var saved = RuntimeContext.Get<IShop>();
                Check("cold start mapped wallet and inventory", saved.Balance() == 75 && saved.Owns("sword"));
                Check("cold start does not replay events", RuntimeContext.Get<Receipt>().Count == 0);
                Check("derived delete", stamps.DeleteByVersion(2) == 1 && !stamps.ExistsByVersion(2));
                var reset = RuntimeContext.Get<IDocumentReset>();
                Check("saved documents exist", reset.HasDocuments);
                reset.DeleteAll();
                Check("reset clears documents", !reset.HasDocuments && saved.Balance() == 100 && !saved.Owns("sword"));
                CheckDisk();
                RuntimeContext.Current.Dispose();
                Finish("reopen");
                yield break;
            }

            GameLog.Debug("player-log-probe");
            Check("Resources logging config and custom sink", RuntimeContext.Get<PlayerSink>().Seen);
            Check("Awake, profile, primary, collection and PostConstruct", m_Injected &&
                SceneBean == RuntimeContext.ScopeOf(gameObject.scene).Get<PerScene>());
            Check("component family and autowire listener", RuntimeContext.Get<Listener>().Injections == 1);
            Check("required settings from JSON and ScriptableObject", RuntimeContext.Get<ShopSettings>().startingBalance == 100 &&
                RuntimeContext.Get<PlayerSettingsAsset>().Capacity == 37);
            Check("catalog derived query", RuntimeContext.Get<IByPrice>().FindByPrice(25).Count == 1);
            Check("transient lifetime", RuntimeContext.Get<PerCall>() != RuntimeContext.Get<PerCall>());
            var scene = SceneManager.CreateScene("temporary");
            var other = RuntimeContext.ScopeOf(scene).Get<PerScene>();
            Check("scene isolation", other != SceneBean && other.Ready == 1);
            yield return SceneManager.UnloadSceneAsync(scene);
            Check("scene unload disposes only its scope", other.Disposals == 1 && SceneBean.Disposals == 0);
            CheckOwnership();
            CheckBoundaries();
            CheckMemoryStore();
            var coordination = CheckCoordination();
            var limit = Time.realtimeSinceStartup + 10;
            while (!coordination.IsCompleted && Time.realtimeSinceStartup < limit) yield return null;
            Check("programmatic coordination completed", coordination.Status == TaskStatus.RanToCompletion);
            if (coordination.IsFaulted) m_Failures.Add(coordination.Exception.ToString());
            yield return CheckCancellation();
            yield return CheckQueues();

            var ticks = new ManualTicks();
            using (RuntimeContext.Get<ITickRegistry>().Add(ticks))
                yield return null;
            int observed = ticks.Count;
            yield return null;
            Check("manual tick registration disposed", observed > 0 && ticks.Count == observed);

            var round = RuntimeContext.Get<Round>();
            var elements = RuntimeContext.Get<Elements>();
            var job = RuntimeContext.Get<JobRound>();
            var counters = RuntimeContext.Get<SmokeCounters>();
            var deadline = Time.realtimeSinceStartup + 10;
            while ((!round.Applied || !elements.Applied || !job.Applied || counters.Fixed == 0) &&
                   Time.realtimeSinceStartup < deadline) yield return null;
            Check("pool round with parallel loop", round.Applied);
            Check("background statistics", RuntimeContext.Get<IBackgroundStats>().TryGet(nameof(Round), out var stat) &&
                stat.Rounds == 1 && stat.Failures == 0);
            Check("per-element computation", elements.Applied);
            Check("Unity job computation", job.Applied);
            Check("fixed and late player loop", counters.Fixed > 0 && counters.Late > 0);

            var prices = RuntimeContext.Get<IPrices>();
            CheckLru();
            Check("custom advice and sync cache hit", prices is GeneratedProxy && prices.Quote("sword") == 25 &&
                prices.Quote("sword") == 25 && RuntimeContext.Get<Audit>().Calls > 0);
            prices.Evict("sword");
            Check("cache eviction", prices.Quote("sword") == 26);
            var miss = prices.Next(1);
            var hit = prices.Next(1);
            Check("Task<int> cache", miss.Status == TaskStatus.RanToCompletion && hit.Status == TaskStatus.RanToCompletion &&
                miss.Result == 1 && hit.Result == 1);
            var deliveries = 0;
            for (int i = 0; i < 2; i++)
            {
                prices.Fetch(1).Then(value =>
                {
                    Check("queued transactional Pending cache value", value.Value == 1);
                    deliveries++;
                });
                Check("Pending delivery deferred", deliveries == i);
                deadline = Time.realtimeSinceStartup + 10;
                while (deliveries == i && Time.realtimeSinceStartup < deadline) yield return null;
                Check("Pending delivered", deliveries == i + 1);
            }

            var asyncComplete = 0;
            Task<int> firstTask = null;
            Task<SmokeOther> mainTask = null;
            Task plainTask = null;
            Task faultedTask = null;
            Pending<object> dispatched = null;
            Pending<object> barrier = null;
            var asyncMainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            try
            {
                var shop = RuntimeContext.Get<IShop>();
                Check("[Transactional] service is a generated proxy", shop is GeneratedProxy);
                var wallet = RuntimeContext.Get<IWalletDocument>();
                Check("generated document initially missing", wallet is GeneratedProxy && wallet.Read().Status == LoadStatus.Missing);
                Check("validator rejects negative balance", Throws<DocumentValidationException>(() => wallet.Save(new Wallet(-1))));
                var receipt = RuntimeContext.Get<Receipt>();
                var rolledBack = false;
                using (RuntimeContext.Get<ITransactionManager>().BeginScope())
                {
                    TransactionSynchronization.AfterRollback(() => rolledBack = true);
                    shop.Buy("sword");
                    Check("nested write visible, receipt deferred", shop.Balance() == 75 && shop.Owns("sword") && receipt.Count == 0);
                }
                Check("both writes and receipt rolled back", rolledBack && receipt.Count == 0 && !shop.Owns("sword") &&
                    wallet.Read().Status == LoadStatus.Missing);
                var events = RuntimeContext.Get<IEventPublisher>();
                var purchases = 0;
                var subscription = events.Subscribe<ItemPurchased>(evt => purchases++);

                Check("starting balance", shop.Balance() == 100);
                shop.Buy("sword");
                Check("balance after purchase", shop.Balance() == 75);
                Check("sword owned", shop.Owns("sword"));
                Check("purchase event", purchases == 1);
                Check("after commit receipt", receipt.Count == 1);
                Check("second purchase refused", Throws<InvalidOperationException>(() => shop.Buy("sword")));
                Check("unknown item refused", Throws<ArgumentException>(() => shop.Buy("nitro")));
                Check("balance unchanged by refusals", shop.Balance() == 75);
                subscription.Dispose();

                var catalog = RuntimeContext.Get<IShopCatalog>();
                Check("catalog is a generated proxy", catalog is GeneratedProxy);
                Check("catalog item", catalog.Find("sword") != null && catalog.Find("sword").price == 25);
                Check("catalog ids", catalog.Ids().Count == 1);

                var inventory = RuntimeContext.Get<IInventoryRepository>();
                Check("derived query", inventory.FindByItemId("sword").Count == 1);

                var strategies = RuntimeContext.Strategies<SmokeKind, ISmokeStrategy>();
                Check("enum-keyed strategy", strategies.Require(SmokeKind.Beta).Name == "beta");

                PrepareRecovery();

                var asyncService = RuntimeContext.Get<IAsyncSmoke>();
                Check("[Async] service is a generated proxy", asyncService is GeneratedProxy);
                asyncService.Build("background").Then(result =>
                {
                    Check("[Async] background result", result.Value == "background");
                    Check("[Async] Then on main thread", System.Threading.Thread.CurrentThread.ManagedThreadId == asyncMainThread);
                    asyncComplete++;
                });
                asyncService.Other().Then(result =>
                {
                    Check("[Async] second closed generic", result.Value == 42);
                    asyncComplete++;
                });
                asyncService.Fail().Catch(failure =>
                {
                    Check("[Async] expected failure", failure.Message == "expected smoke failure");
                    Check("[Async] Catch on main thread", System.Threading.Thread.CurrentThread.ManagedThreadId == asyncMainThread);
                    asyncComplete++;
                });
                asyncService.Throw().Catch(failure =>
                {
                    Check("[Async]+[Transactional] propagates exception", failure.Message == "expected transactional failure");
                    asyncComplete++;
                });
                asyncService.Build("discard").Then(result => m_Failures.Add("discarded callback ran")).Discard();
                var taskService = RuntimeContext.Get<ITaskSmoke>();
                Check("task advice service is generated proxy", taskService is GeneratedProxy);
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                firstTask = taskService.Compute("same", gate.Task);
                Check("single flight shares in-flight result", ReferenceEquals(firstTask, taskService.Compute("same", gate.Task)));
                gate.SetResult(true);
                plainTask = taskService.Plain();
                var faults = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                faults.SetException(new Exception[] { new OperationCanceledException("smoke fault"), new ArgumentException("second smoke fault") });
                faultedTask = taskService.Faulted(faults.Task);
                var queue = RuntimeContext.Get<IBackgroundQueue>();
                dispatched = queue.Enqueue("smoke", () => { mainTask = taskService.OnMain(); });
                barrier = queue.Barrier("smoke");
                RuntimeContext.Get<IBackgroundSettings>().Apply(new BackgroundSettings { mode = BackgroundSettings.ModeInline });
                asyncService.Build("inline").Then(result =>
                {
                    Check("[Async] inline result", result.Value == "inline");
                    asyncComplete++;
                });
            }
            catch (Exception exception)
            {
                m_Failures.Add("unexpected " + exception);
            }

            for (var frame = 0; frame < 10; frame++)
                yield return null;
            deadline = Time.realtimeSinceStartup + 10;
            while (Time.realtimeSinceStartup < deadline && asyncComplete < 5)
                yield return null;
            Check("[Async] callbacks completed", asyncComplete == 5);
            while (Time.realtimeSinceStartup < deadline && (firstTask == null || !firstTask.IsCompleted ||
                 dispatched == null || !dispatched.IsDone || barrier == null || !barrier.IsDone ||
                 mainTask == null || !mainTask.IsCompleted || plainTask == null || !plainTask.IsCompleted || faultedTask == null || !faultedTask.IsCompleted))
                yield return null;
            Check("AOP faulted OCE is not cancellation", faultedTask != null && faultedTask.IsFaulted && !faultedTask.IsCanceled);
            Check("AOP preserves all fault exceptions", faultedTask != null && faultedTask.Exception != null && faultedTask.Exception.InnerExceptions.Count == 2);
            Check("task value result and transaction", firstTask != null && firstTask.Status == TaskStatus.RanToCompletion && firstTask.Result == 42);
            Check("named queue barrier", dispatched != null && dispatched.TryTake(out _) && barrier != null && barrier.TryTake(out _));
            Check("main thread advice and external reference result", mainTask != null && mainTask.Status == TaskStatus.RanToCompletion && mainTask.Result.Value == asyncMainThread);
            Check("plain task advice", plainTask != null && plainTask.Status == TaskStatus.RanToCompletion);
            try
            {
                Check("lifecycle started once", counters.Starts == 1);
                Check("ticks run", counters.Ticks >= 5);
                Check("injected enum-keyed registry", counters.Strategy == "alpha");
                var afterStop = RuntimeContext.Get<IAsyncSmoke>();
                RuntimeContext.Current.Dispose();
                Check("lifecycle stop and pool release", counters.Stops == 1 && round.Released);
                var refused = afterStop.Build("after stop");
                Check("[Async] call after shutdown is cancelled", refused.IsDone && refused.IsCancelled &&
                    refused.Failure is OperationCanceledException);
            }
            catch (Exception exception)
            {
                m_Failures.Add("unexpected " + exception);
            }

            Finish("run");
        }

        private void CheckOwnership()
        {
            using var owner = new AsyncScope();
            using var latest = new LatestOperation(owner.Token);
            using var first = latest.Begin();
            using var second = latest.Begin();
            Check("latest operation supersedes request", first.Token.IsCancellationRequested && !first.IsCurrent && second.IsCurrent);
            owner.Dispose();
            Check("owner cancellation", second.Token.IsCancellationRequested);
            using var routes = new KeyedSubscriptions<int, int>();
            int sum = 0;
            using (var scope = new SubscriptionScope())
            {
                scope.Add(routes.Subscribe(1, value => sum += value));
                routes.Publish(2, 10);
                routes.Publish(1, 1);
            }
            routes.Publish(1, 10);
            Check("key routing and scoped unsubscribe", sum == 1);
        }

        private void CheckDisk()
        {
            var store = RuntimeContext.Get<IDocumentStore>() as FileDocumentStore;
            Check("file store flushed without loss", store != null && store.WaitForDisk(TimeSpan.FromSeconds(5)) && store.LostChanges == 0);
        }

        private void Finish(string phase)
        {
            foreach (var failure in m_Failures)
                Debug.Log("SMOKE FAILED: " + failure);
            Debug.Log(m_Failures.Count == 0 ? "UNISPRING SMOKE PASSED " + phase : "UNISPRING SMOKE FAILED");
            Application.Quit(m_Failures.Count == 0 ? 0 : 1);
        }

        private void Check(string what, bool held)
        {
            Debug.Log("SMOKE " + (held ? "ok   " : "FAIL ") + what);
            if (!held)
                m_Failures.Add(what);
        }

        private static bool Throws<T>(Action action)
            where T : Exception
        {
            try
            {
                action();
                return false;
            }
            catch (T)
            {
                return true;
            }
        }
    }
}
