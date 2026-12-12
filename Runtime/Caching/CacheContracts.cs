using System;
using System.Collections.Generic;

namespace UniSpring.Caching
{
    /// <summary>
    /// One named cache, in the spirit of Spring's <c>Cache</c>. Keys are what <see cref="CacheableAttribute"/>
    /// builds from the arguments; values are what the methods returned (never null). Every member may be called
    /// from any thread at the same time.
    /// <para>
    /// A bean (<c>[Component]</c>) implementing this interface is a custom cache: <see cref="ICacheManager"/>
    /// hands it out under its <see cref="Name"/>. A name without such a bean gets an in-memory
    /// <see cref="MemoryCache"/> with <see cref="MemoryCache.DefaultCapacity"/> entries.
    /// </para>
    /// </summary>
    public interface ICache
    {
        /// <summary>The name methods refer to in <see cref="CacheableAttribute.CacheName"/>.</summary>
        string Name { get; }

        /// <summary>The value stored under <paramref name="key"/>; false when there is none.</summary>
        bool TryGet(object key, out object value);

        /// <summary>Stores <paramref name="value"/> under <paramref name="key"/>, replacing what was there.</summary>
        void Put(object key, object value);

        /// <summary>Removes the value under <paramref name="key"/>, if any.</summary>
        void Evict(object key);

        /// <summary>Removes every value.</summary>
        void Clear();
    }

    /// <summary>
    /// The caches by name, in the spirit of Spring's <c>CacheManager</c>. The package's default manager hands out
    /// the <see cref="ICache"/> beans by name and makes a <see cref="MemoryCache"/> for any other name. To replace
    /// it, declare your own manager bean and mark it <c>[Primary]</c>.
    /// </summary>
    public interface ICacheManager
    {
        /// <summary>The cache called <paramref name="name"/>; made on first use when no bean has that name.</summary>
        ICache GetCache(string name);

        /// <summary>The names of the caches known so far.</summary>
        IReadOnlyCollection<string> CacheNames { get; }
    }

    /// <summary>
    /// Caches what a bean method returns, in the spirit of Spring's <c>@Cacheable</c>: a call whose key is in the
    /// cache returns the stored value without running the method; otherwise the method runs and its result is
    /// stored. The key is made from the arguments named by <see cref="Key"/> or <see cref="Keys"/>, or from all
    /// arguments except a <c>CancellationToken</c> when neither is set. Only the arguments make the key: two methods
    /// that share a cache share their entries.
    /// <para>
    /// The method may return a plain value, <c>Task&lt;T&gt;</c> or <c>Pending&lt;T&gt;</c> (with <c>[Async]</c>;
    /// the cache is checked before the work is queued, so a hit queues nothing and is delivered at once). For a task
    /// or a pending result the value is stored when the work ends with a result. Null results, failures,
    /// cancellations, discarded results and results made while the cache had an eviction are not stored. A hit on a
    /// pending result is delivered as a miss is: by the scheduler on the main thread. The stored object itself is
    /// handed to every caller: return values nobody changes.
    /// </para>
    /// <para>
    /// As with every advice, only calls through the interface are intercepted. Generic methods, ref/out parameters,
    /// <c>void</c>, plain <c>Task</c> and other awaitables or iterators (<c>ValueTask</c>, <c>Awaitable</c>,
    /// <c>IEnumerator</c>) are refused when the bean is created.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
    public sealed class CacheableAttribute : Attribute
    {
        public CacheableAttribute(string cacheName)
        {
            CacheName = cacheName;
        }

        /// <summary>The <see cref="ICache.Name"/> of the cache.</summary>
        public string CacheName { get; }

        /// <summary>The one argument that makes the key.</summary>
        public string Key { get; set; }

        /// <summary>The arguments that make the key, together.</summary>
        public string[] Keys { get; set; }

        /// <summary>
        /// Calls with the same key that miss at the same time run the method once and all get its result, as with
        /// Spring's <c>sync = true</c>. Each key has its own lock; calls of other keys never wait. A plain method's
        /// other callers wait for the first one; for a task or a pending result only the start of the call is under
        /// the key's lock, and every caller gets its own result object, so one caller's <c>Discard</c> leaves the
        /// work for the others. A method with a <c>CancellationToken</c> is refused: one caller's token cannot stop
        /// work the others share. A call that comes back to its own key on the same thread throws.
        /// </summary>
        public bool Sync { get; set; }
    }

    /// <summary>
    /// Removes entries from a cache when a bean method succeeds, in the spirit of Spring's <c>@CacheEvict</c>. The
    /// key is made as for <see cref="CacheableAttribute"/>; <see cref="AllEntries"/> clears the whole cache instead.
    /// For a task or a pending result the eviction happens when the work ends with success, unless
    /// <see cref="BeforeInvocation"/> asks for it before the call. Several can be put on one method.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = true)]
    public sealed class CacheEvictAttribute : Attribute
    {
        public CacheEvictAttribute(string cacheName)
        {
            CacheName = cacheName;
        }

        public string CacheName { get; }

        public string Key { get; set; }

        public string[] Keys { get; set; }

        /// <summary>Clear the whole cache instead of one key.</summary>
        public bool AllEntries { get; set; }

        /// <summary>Evict before the method runs, whether it then succeeds or not.</summary>
        public bool BeforeInvocation { get; set; }
    }
}
