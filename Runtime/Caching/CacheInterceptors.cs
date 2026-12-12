using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;
using UniSpring.Logging;

namespace UniSpring.Caching
{
    /// <summary>
    /// The advice behind <see cref="CacheableAttribute"/>. Outermost of the package's advice (before
    /// <c>[Async]</c>, -10000): a hit queues no work, takes no lock and opens no transaction.
    /// </summary>
    [Component]
    [Order(-11000)]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class CacheableInterceptor : IMethodInterceptor
    {
        private readonly ICacheManager m_Manager;
        private readonly CacheFlights m_Flights;
        private readonly BackgroundShared m_Shared;
        private readonly ConcurrentDictionary<MethodInfo, Plan> m_Plans = new ConcurrentDictionary<MethodInfo, Plan>();

        public CacheableInterceptor(ICacheManager manager, CacheFlights flights, BackgroundShared shared)
        {
            m_Manager = manager ?? throw new ArgumentNullException(nameof(manager));
            m_Flights = flights ?? throw new ArgumentNullException(nameof(flights));
            m_Shared = shared ?? throw new ArgumentNullException(nameof(shared));
        }

        public bool Matches(MethodInfo targetMethod)
        {
            if (targetMethod == null || !targetMethod.IsDefined(typeof(CacheableAttribute), true))
                return false;
            m_Plans.GetOrAdd(targetMethod, MakePlan);
            return true;
        }

        public object Invoke(IMethodInvocation invocation)
        {
            var plan = m_Plans.GetOrAdd(invocation.TargetMethod, MakePlan);
            var key = plan.Key.Get(invocation);
            object stored;
            if (TryGet(plan, key, out stored))
                return plan.Shape.Hit(stored, plan.Cache.Name, m_Shared);
            var epoch = m_Flights.Epoch(plan.Cache);
            if (!plan.Sync)
                return plan.Shape.Watch(invocation.Proceed(), (value, ok) => Store(plan, key, value, ok, epoch));
            var flight = new CacheFlights.Flight(plan.Cache, key, plan.Shape);
            return plan.Shape.Deferred ? RunShared(plan, key, epoch, flight, invocation) : RunPlain(plan, key, epoch, flight, invocation);
        }

        /// <summary>A plain method under Sync: the first caller of the key runs it, the others of that key wait for its result.</summary>
        private object RunPlain(Plan plan, object key, long epoch, CacheFlights.Flight flight, IMethodInvocation invocation)
        {
            bool mine;
            var entry = m_Flights.Enter(flight, out mine);
            if (!mine)
            {
                if (entry.Owner == Thread.CurrentThread.ManagedThreadId)
                    throw new InvalidOperationException("UniSpring Caching: " + CacheMethods.Describe(invocation.TargetMethod) +
                        " calls itself with the same key under Sync; it would wait for itself.");
                entry.Done.Wait();
                if (entry.Failure != null)
                    ExceptionDispatchInfo.Capture(entry.Failure).Throw();
                return entry.Running;
            }

            try
            {
                object stored;
                if (TryGet(plan, key, out stored))
                    return entry.Running = plan.Shape.Hit(stored, plan.Cache.Name, m_Shared);
                var result = invocation.Proceed();
                entry.Running = result;
                Store(plan, key, result, true, epoch);
                return result;
            }
            catch (Exception failure)
            {
                entry.Failure = failure;
                throw;
            }
            finally
            {
                m_Flights.Leave(flight, entry);
                entry.Done.Set();
            }
        }

        /// <summary>
        /// A task or pending method under Sync: the first caller of the key starts it (under that key's own lock, which
        /// covers only the start), the others of the key join the running work.
        /// </summary>
        private object RunShared(Plan plan, object key, long epoch, CacheFlights.Flight flight, IMethodInvocation invocation)
        {
            bool mine;
            var entry = m_Flights.Enter(flight, out mine);
            lock (entry.Gate)
            {
                if (!entry.Started)
                {
                    entry.Started = true;
                    object stored;
                    if (TryGet(plan, key, out stored))
                    {
                        m_Flights.Leave(flight, entry);
                        return plan.Shape.Hit(stored, plan.Cache.Name, m_Shared);
                    }
                    try
                    {
                        var running = invocation.Proceed();
                        if (running == null)
                        {
                            m_Flights.Leave(flight, entry);
                            return null;
                        }
                        plan.Shape.Own(running);
                        var joined = plan.Shape.Join(running);
                        entry.Running = running;
                        plan.Shape.Watch(running, (value, ok) =>
                        {
                            Store(plan, key, value, ok, epoch);
                            m_Flights.Leave(flight, entry);
                        });
                        return joined;
                    }
                    catch
                    {
                        m_Flights.Leave(flight, entry);
                        throw;
                    }
                }
                if (entry.Running != null)
                    return plan.Shape.Join(entry.Running);
            }

            // the caller that started this key's entry shared no work (it hit, or its call failed to start): go alone
            object again;
            if (TryGet(plan, key, out again))
                return plan.Shape.Hit(again, plan.Cache.Name, m_Shared);
            return plan.Shape.Watch(invocation.Proceed(), (value, ok) => Store(plan, key, value, ok, epoch));
        }

        private static bool TryGet(Plan plan, object key, out object stored)
        {
            try
            {
                if (!plan.Cache.TryGet(key, out stored))
                    return false;
                if (stored != null)
                    return true;
                GameLog.Error("Caching: cache '" + plan.Cache.Name + "' returned null for a key it holds; the method runs instead.");
                return false;
            }
            catch (Exception exception)
            {
                GameLog.Error("Caching: reading cache '" + plan.Cache.Name + "' failed; the method runs instead.", exception);
                stored = null;
                return false;
            }
        }

        private void Store(Plan plan, object key, object value, bool ok, long epoch)
        {
            // an eviction while the result was being made: it may be stale
            if (!ok || value == null || m_Flights.Epoch(plan.Cache) != epoch)
                return;
            try
            {
                plan.Cache.Put(key, value);
            }
            catch (Exception exception)
            {
                GameLog.Error("Caching: storing into cache '" + plan.Cache.Name + "' failed.", exception);
            }
        }

        private Plan MakePlan(MethodInfo method)
        {
            var attribute = method.GetCustomAttribute<CacheableAttribute>(true);
            CacheMethods.Validate(method, attribute.CacheName, "[Cacheable]");
            var shape = CacheShape.For(method.ReturnType);
            if (!shape.HasResult)
                throw new NotSupportedException("UniSpring Caching: [Cacheable] needs a result to store; " +
                    CacheMethods.Describe(method) + " returns " + method.ReturnType.Name + ".");
            if (attribute.Sync && method.GetParameters().Any(parameter => parameter.ParameterType == typeof(CancellationToken)))
                throw new NotSupportedException("UniSpring Caching: [Cacheable(Sync = true)] shares one call between callers and " +
                    "cannot follow one caller's CancellationToken: " + CacheMethods.Describe(method) + ".");
            return new Plan
            {
                Cache = m_Manager.GetCache(attribute.CacheName),
                Key = CacheMethods.Key(method, attribute.Key, attribute.Keys),
                Shape = shape,
                Sync = attribute.Sync
            };
        }

        private sealed class Plan
        {
            public ICache Cache;
            public ArgumentKey Key;
            public CacheShape Shape;
            public bool Sync;
        }
    }

    /// <summary>The advice behind <see cref="CacheEvictAttribute"/>; runs just inside <see cref="CacheableInterceptor"/>.</summary>
    [Component]
    [Order(-10900)]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class CacheEvictInterceptor : IMethodInterceptor
    {
        private readonly ICacheManager m_Manager;
        private readonly CacheFlights m_Flights;
        private readonly ConcurrentDictionary<MethodInfo, Plan> m_Plans = new ConcurrentDictionary<MethodInfo, Plan>();

        public CacheEvictInterceptor(ICacheManager manager, CacheFlights flights)
        {
            m_Manager = manager ?? throw new ArgumentNullException(nameof(manager));
            m_Flights = flights ?? throw new ArgumentNullException(nameof(flights));
        }

        public bool Matches(MethodInfo targetMethod)
        {
            if (targetMethod == null || !targetMethod.IsDefined(typeof(CacheEvictAttribute), true))
                return false;
            m_Plans.GetOrAdd(targetMethod, MakePlan);
            return true;
        }

        public object Invoke(IMethodInvocation invocation)
        {
            var plan = m_Plans.GetOrAdd(invocation.TargetMethod, MakePlan);
            var keys = new object[plan.Evictions.Length];
            for (var index = 0; index < keys.Length; index++)
                keys[index] = plan.Evictions[index].All ? null : plan.Evictions[index].Key.Get(invocation);
            Evict(plan, keys, true);
            if (!plan.After)
                return invocation.Proceed();
            return plan.Shape.Watch(invocation.Proceed(), (value, ok) =>
            {
                if (ok)
                    Evict(plan, keys, false);
            });
        }

        private void Evict(Plan plan, object[] keys, bool before)
        {
            for (var index = 0; index < keys.Length; index++)
            {
                var eviction = plan.Evictions[index];
                if (eviction.Before != before)
                    continue;
                // results being made now are not stored, and later callers do not join them
                m_Flights.Evicted(eviction.Cache, keys[index]);
                try
                {
                    if (eviction.All)
                        eviction.Cache.Clear();
                    else
                        eviction.Cache.Evict(keys[index]);
                }
                catch (Exception exception)
                {
                    GameLog.Error("Caching: evicting from cache '" + eviction.Cache.Name + "' failed.", exception);
                }
            }
        }

        private Plan MakePlan(MethodInfo method)
        {
            var evictions = method.GetCustomAttributes<CacheEvictAttribute>(true).Select(attribute =>
            {
                CacheMethods.Validate(method, attribute.CacheName, "[CacheEvict]");
                if (attribute.AllEntries && (attribute.Key != null || attribute.Keys != null))
                    throw new ArgumentException("UniSpring Caching: [CacheEvict] with AllEntries takes no key: " + CacheMethods.Describe(method));
                return new Eviction
                {
                    Cache = m_Manager.GetCache(attribute.CacheName),
                    Key = attribute.AllEntries ? null : CacheMethods.Key(method, attribute.Key, attribute.Keys),
                    All = attribute.AllEntries,
                    Before = attribute.BeforeInvocation
                };
            }).ToArray();
            return new Plan
            {
                Evictions = evictions,
                After = evictions.Any(eviction => !eviction.Before),
                Shape = CacheShape.For(method.ReturnType)
            };
        }

        private sealed class Plan
        {
            public Eviction[] Evictions;
            public bool After;
            public CacheShape Shape;
        }

        private sealed class Eviction
        {
            public ICache Cache;
            public ArgumentKey Key;
            public bool All;
            public bool Before;
        }
    }
}
