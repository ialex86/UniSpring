using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using ShopExample;
using UniSpring.Data;
using UniSpring.DependencyInjection;
using UniSpring.Background;
using UnityEngine;

namespace UniSpringSmoke
{
    /// <summary>
    /// Runs in the IL2CPP player: exercises DI, generated proxies (transactions, repositories, catalog), events,
    /// ticks, lifecycle, a value-type strategy key and the file store, then quits with 0 when everything held.
    /// </summary>
    public sealed class SmokeRunner : MonoBehaviour
    {
        private readonly List<string> m_Failures = new List<string>();

        private IEnumerator Start()
        {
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
                RuntimeContext.Get<IDocumentReset>().DeleteAll();
                Check("backend is IL2CPP", Application.platform != RuntimePlatform.OSXEditor);

                var shop = RuntimeContext.Get<IShop>();
                Check("[Transactional] service is a generated proxy", shop is GeneratedProxy);
                var events = RuntimeContext.Get<IEventPublisher>();
                var purchases = 0;
                var subscription = events.Subscribe<ItemPurchased>(evt => purchases++);

                Check("starting balance", shop.Balance() == 100);
                shop.Buy("sword");
                Check("balance after purchase", shop.Balance() == 75);
                Check("sword owned", shop.Owns("sword"));
                Check("purchase event", purchases == 1);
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

                var store = RuntimeContext.Get<IDocumentStore>() as FileDocumentStore;
                Check("file store installed", store != null);
                Check("saves reach the disk", store != null && store.WaitForDisk(TimeSpan.FromSeconds(5)));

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
            for (var frame = 0; frame < 120 && asyncComplete < 5; frame++)
                yield return null;
            Check("[Async] callbacks completed", asyncComplete == 5);
            for (var frame = 0; frame < 120 && (firstTask == null || !firstTask.IsCompleted ||
                 dispatched == null || !dispatched.IsDone || barrier == null || !barrier.IsDone ||
                 mainTask == null || !mainTask.IsCompleted || plainTask == null || !plainTask.IsCompleted || faultedTask == null || !faultedTask.IsCompleted); frame++)
                yield return null;
            Check("AOP faulted OCE is not cancellation", faultedTask != null && faultedTask.IsFaulted && !faultedTask.IsCanceled);
            Check("AOP preserves all fault exceptions", faultedTask != null && faultedTask.Exception != null && faultedTask.Exception.InnerExceptions.Count == 2);
            Check("task value result and transaction", firstTask != null && firstTask.Status == TaskStatus.RanToCompletion && firstTask.Result == 42);
            Check("named queue barrier", dispatched != null && dispatched.TryTake(out _) && barrier != null && barrier.TryTake(out _));
            Check("main thread advice and external reference result", mainTask != null && mainTask.Status == TaskStatus.RanToCompletion && mainTask.Result.Value == asyncMainThread);
            Check("plain task advice", plainTask != null && plainTask.Status == TaskStatus.RanToCompletion);
            try
            {
                var counters = RuntimeContext.Get<SmokeCounters>();
                Check("lifecycle started once", counters.Starts == 1);
                Check("ticks run", counters.Ticks >= 5);
                Check("injected enum-keyed registry", counters.Strategy == "alpha");
                var afterStop = RuntimeContext.Get<IAsyncSmoke>();
                RuntimeContext.Current.Dispose();
                var refused = afterStop.Build("after stop");
                Check("[Async] call after shutdown is cancelled", refused.IsDone && refused.IsCancelled &&
                    refused.Failure is OperationCanceledException);
            }
            catch (Exception exception)
            {
                m_Failures.Add("unexpected " + exception);
            }

            foreach (var failure in m_Failures)
                Debug.Log("SMOKE FAILED: " + failure);
            Debug.Log(m_Failures.Count == 0 ? "UNISPRING SMOKE PASSED" : "UNISPRING SMOKE FAILED");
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
