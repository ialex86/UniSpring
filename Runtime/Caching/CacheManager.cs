using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UniSpring.DependencyInjection;

namespace UniSpring.Caching
{
    /// <summary>The default <see cref="ICacheManager"/>: the cache beans by name, a <see cref="MemoryCache"/> for any other name.</summary>
    [Component]
    [Lifetime(BeanLifetime.Application)]
    internal sealed class CacheManager : ICacheManager
    {
        private readonly ConcurrentDictionary<string, ICache> m_Caches = new ConcurrentDictionary<string, ICache>(StringComparer.Ordinal);

        public CacheManager(IReadOnlyList<ICache> caches)
        {
            foreach (var cache in caches ?? Array.Empty<ICache>())
            {
                if (cache == null || string.IsNullOrWhiteSpace(cache.Name))
                    throw new InvalidOperationException("UniSpring Caching: a cache bean needs a name: " + cache?.GetType().FullName);
                if (!m_Caches.TryAdd(cache.Name, cache))
                    throw new InvalidOperationException("UniSpring Caching: two cache beans are called '" + cache.Name + "'.");
            }
        }

        public ICache GetCache(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("A cache needs a name.", nameof(name));
            return m_Caches.GetOrAdd(name, made => new MemoryCache(made));
        }

        public IReadOnlyCollection<string> CacheNames => new List<string>(m_Caches.Keys);
    }
}
