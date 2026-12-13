using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ShopExample;
using UniSpring.Background;
using UniSpring.Caching;
using UniSpring.Data;
using UniSpring.DependencyInjection;
using UniSpring.Transactions;
using UnityEngine;

namespace UniSpringSmoke
{
    public sealed partial class SmokeRunner
    {
        private void CheckBoundaries()
        {
            var options = new ContextOptions
            {
                Profiles = new HashSet<string> { "BoundaryTest" },
                Configure = scope => scope.RegisterInstance(new SmokeOther()),
                Boundaries = new ModuleBoundaryOptions
                {
                    Enabled = true, Strict = false, InternalLayerSuffixes = new[] { ".UserTypes" }
                }
            };
            var types = new[] { typeof(CrossModule) };
            using (var context = ApplicationContext.Build(types, options))
                Check("cross-assembly dependency reported", context.BoundaryViolations.Count == 1);
            options.Boundaries.Strict = true;
            Check("strict module boundary enforced", Throws<InvalidOperationException>(() =>
            {
                using var rejected = ApplicationContext.Build(types, options);
            }));
        }

        private void CheckLru()
        {
            var cache = RuntimeContext.Get<ICacheManager>().GetCache("tiny");
            cache.Put(1, "a");
            cache.Put(2, "b");
            cache.TryGet(1, out _);
            cache.Put(3, "c");
            Check("custom cache and LRU", cache is TinyCache && !cache.TryGet(2, out _) &&
                cache.TryGet(1, out var value) && Equals(value, "a"));
        }

        private void CheckMemoryStore()
        {
            var serializer = RuntimeContext.Get<IDocumentSerializer>();
            var data = DocumentData.InMemory(serializer).With(new WalletMapper()).With(new WalletValidator());
            var wallets = data.Repository<IRecovery>();
            data.Transactions.Run(() => wallets.Save("valid", new Wallet(8)));
            Check("in-memory mapped repository", wallets.Read("valid").Value?.Balance == 8);
            data.Store.Write(nameof(Wallet), "invalid", serializer.Write(new WalletRecord { balance = -1 }));
            data.Store.Write(nameof(Wallet), "unreadable", new byte[] { 123 });
            Check("strict invalid read and guard", wallets.Read("invalid").Status == LoadStatus.Invalid &&
                Throws<DocumentDamagedException>(() => wallets.Save("invalid", new Wallet(1))));
            Check("strict unreadable read and guard", wallets.Read("unreadable").Status == LoadStatus.Unreadable &&
                Throws<DocumentDamagedException>(() => wallets.Save("unreadable", new Wallet(1))));
            var upgrade = new Upgrade();
            data.Migrate(new Seed(), upgrade);
            data.Store.Delete("UniSpring", "migrations");
            data.Migrate(new Seed(), upgrade);
            var stamp = data.Repository<IStamps>().Read("seed").Value;
            Check("migration replay after metadata loss", upgrade.Runs == 2 && stamp?.version == 2 && stamp.value == "original");
        }

        private void PrepareRecovery()
        {
            // The shell damages both primary files only after this process exits.
            var wallets = RuntimeContext.Get<IRecovery>();
            wallets.Save("a", new Wallet(11));
            wallets.Save("b", new Wallet(22));
            CheckDisk();
            wallets.Save("b", new Wallet(33));
            CheckDisk();
        }

        private void CheckRecovery()
        {
            var wallets = RuntimeContext.Get<IRecovery>();
            Check("damaged file protected", wallets.Read("a").Status == LoadStatus.Damaged &&
                Throws<DocumentDamagedException>(() => wallets.Save("a", new Wallet(0))));
            wallets.Delete("a");
            wallets.Save("a", new Wallet(42));
            Check("explicit recovery after deletion", wallets.Read("a").Value?.Balance == 42);
            Check("backup recovered after cold start", RuntimeContext.Get<IDocumentStore>().Read(nameof(Wallet), "b").FromBackup &&
                wallets.Read("b").Value?.Balance == 22);
        }

        private async Task CheckCoordination()
        {
            using var keyed = new KeyedLock<int>();
            using (await keyed.AcquireAsync(1))
            using (await keyed.AcquireAsync(2))
                Check("independent keys held", keyed.Snapshot().Length == 2);
            Check("idle keys reclaimed", keyed.Snapshot().Length == 0);

            using var mutex = new AsyncLock();
            using (await mutex.AcquireAsync())
            {
                try
                {
                    using var unexpected = await mutex.AcquireAsync(timeoutMilliseconds: 0);
                    Check("lock timeout", false);
                }
                catch (TimeoutException) { Check("lock timeout", true); }
            }

            var main = RuntimeContext.Get<IMainThreadDispatcher>();
            using var flight = new SingleFlight<int, int>();
            var producer = flight.Run(1, () => main.InvokeAsync(() => 42, alwaysQueue: true));
            var shared = flight.Run(1, () => Task.FromResult(-1));
            Check("deferred dispatch shared by key", !producer.IsCompleted && ReferenceEquals(producer, shared));
            int result = await shared;
            main.RequireMainThread();
            Check("flight completion releases key", result == 42 && await flight.Run(1, () => Task.FromResult(7)) == 7);

            var data = DocumentData.InMemory(RuntimeContext.Get<IDocumentSerializer>());
            var stamps = data.Repository<IStamps>();
            var committed = false;
            await data.Transactions.RunAsync(async () =>
            {
                stamps.Save("async", new Stamp { version = 3 });
                await Task.Yield();
                TransactionSynchronization.AfterCommit(() => committed = true);
                Check("explicit async transaction spans frames", TransactionSynchronization.IsActive && !committed);
            });
            Check("explicit async commit", committed && stamps.ExistsByVersion(3));
        }

        private IEnumerator CheckCancellation()
        {
            var service = RuntimeContext.Get<ITaskSmoke>();
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var active = new AsyncScope();
            using var waiter = new AsyncScope();
            var first = service.Change("wallet", gate.Task, active.Token);
            var second = service.Change("wallet", Task.CompletedTask, waiter.Token);
            var diagnostics = RuntimeContext.Get<IConcurrencyDiagnostics>();
            Check("synchronized writer waiting", !first.IsCompleted && !second.IsCompleted &&
                Array.Exists(diagnostics.SynchronizedLocks(), entry => entry.Held && entry.Waiting == 1));
            waiter.Dispose();
            active.Dispose();
            gate.SetResult(true);
            var deadline = Time.realtimeSinceStartup + 10;
            while ((!first.IsCompleted || !second.IsCompleted) && Time.realtimeSinceStartup < deadline)
                yield return null;
            Check("cancelled writer and waiter release lock", first.IsCanceled && second.IsCanceled &&
                diagnostics.SynchronizedLocks().Length == 0);
            Check("cancelled Task rolls back staged wallet", RuntimeContext.Get<IWalletDocument>().Read().Status == LoadStatus.Missing);
        }

        private IEnumerator CheckQueues()
        {
            var queue = RuntimeContext.Get<IBackgroundQueue>();
            foreach (QueueOverflow policy in Enum.GetValues(typeof(QueueOverflow)))
            {
                string lane = policy.ToString();
                queue.Configure(lane, new QueueOptions(2, policy));
                using var release = new ManualResetEventSlim();
                // The admitted head holds its slot even if the worker has not started yet.
                var head = queue.Enqueue(lane, () =>
                {
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(lane);
                });
                int order = 0;
                var old = queue.EnqueueLatest(lane, "key", () => { order = 1; });
                Action body = () => { order = order * 10 + 2; };
                Pending<object> last = null;
                Task<Pending<object>> admission = null;
                if (policy == QueueOverflow.Wait)
                {
                    admission = queue.EnqueueAsync(lane, body);
                    Check("queue waits for admission", !admission.IsCompleted);
                }
                else if (policy == QueueOverflow.ReplaceLatest)
                    last = queue.EnqueueLatest(lane, "key", body);
                else
                    last = queue.Enqueue(lane, body);
                // Observe a synchronous rejection before the next scheduler delivery.
                if (policy == QueueOverflow.Reject)
                    Check("queue rejects excess work immediately", last.Failure is BackgroundQueueFullException);
                release.Set();
                var deadline = Time.realtimeSinceStartup + 10;
                while (Time.realtimeSinceStartup < deadline)
                {
                    if (admission?.Status == TaskStatus.RanToCompletion) last = admission.Result;
                    if (head.IsDone && old.IsDone && last != null && last.IsDone) break;
                    yield return null;
                }
                bool expected = policy == QueueOverflow.Reject
                    ? old.TryTake(out _) && last?.Failure is BackgroundQueueFullException && order == 1
                    : last != null && last.TryTake(out _) && (policy == QueueOverflow.Wait
                        ? old.TryTake(out _) && order == 12 : old.IsCancelled && order == 2);
                Check("bounded queue " + lane, head.TryTake(out _) && expected);
            }
        }
    }
}
