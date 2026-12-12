# Caching

`UniSpring.Caching` stores what bean methods return, in the spirit of Spring's
cache abstraction (`@Cacheable`, `@CacheEvict`, `Cache`, `CacheManager`).

```csharp
using UniSpring.Background;
using UniSpring.Caching;
using UniSpring.DependencyInjection;

public interface IChunkMeshes
{
    Pending<ChunkMesh> Build(string worldId, int x, int z);
    void Forget(string worldId);
}

[Service]
public sealed class ChunkMeshes : IChunkMeshes
{
    [Cacheable("chunk-meshes", Sync = true)]
    [Async]
    public Pending<ChunkMesh> Build(string worldId, int x, int z) => Pending.Of(Compute(worldId, x, z));

    [CacheEvict("chunk-meshes", AllEntries = true)]
    public void Forget(string worldId) { }
}
```

## `[Cacheable]`

- A call whose key is in the cache returns the stored value and the method does
  not run. Otherwise the method runs and its result is stored.
- The key is made from the arguments named by `Key` (one) or `Keys` (several).
  With neither, every argument except a `CancellationToken` is part of the key.
  Only arguments make the key: methods that name the same cache share entries,
  and must agree on the type they store (a mismatch throws
  `InvalidCastException`). Arguments used in keys need a working `Equals` and
  `GetHashCode`.
- Results may be a plain value, `Task<T>` or `Pending<T>`. A task or a pending
  result is stored when the work ends with a result. Null results, exceptions,
  cancellations and discarded results are never stored, and neither is a result
  made while its cache had an eviction (it may be stale).
- Other awaitables and iterators (`ValueTask<T>`, Unity's `Awaitable<T>`,
  UniTask, `IEnumerator`) end after the call returns and are refused, as are
  `void`, plain `Task`, generic methods and ref/out parameters.
- With `[Async]`, the cache is checked first (the caching advice is ordered
  -11000, outside `[Async]` at -10000): a hit queues no work. Its `Pending<T>`
  is delivered like any other result: by the scheduler's step on the main
  thread, never inside `Then`, and not after the container stopped.
- `Sync = true`: calls with the same key that miss while one call runs share it,
  like Spring's `sync`. Every key has its own lock; other keys never wait.
  - A plain method: the other callers of the key wait for the first one and get
    its result or its exception. A call that comes back to its own key on the
    same thread throws instead of waiting for itself.
  - `Task<T>`: the callers get the same task.
  - `Pending<T>`: each caller gets its own result object that ends with the
    shared work, so one caller's `Discard` does not stop the others. Shared
    work is not stopped when all callers discard it; its result is still stored.
    If the work itself is dropped (a `LatestBy` queue replaced it, the container
    stopped), every caller gets an `OperationCanceledException` in `Catch`.
  - Methods with a `CancellationToken` parameter are refused: one caller's token
    cannot cancel work the others share.
- The stored object itself is handed to every caller. Cache values that nobody
  changes.

## `[CacheEvict]`

- Removes the key (made as above) or, with `AllEntries = true`, clears the cache.
- Runs when the method succeeds; for a task or a pending result, when the work
  ends with a result. `BeforeInvocation = true` evicts before the call, whatever
  happens next. On an `[Async]` method that is when the call is queued, not when
  its body runs: a read in between can store the old value again.
- An eviction also ends the sharing of `Sync` calls running for that key, and
  keeps results being made for that cache from being stored.
- A method may carry several `[CacheEvict]`. It may return anything, `void`
  included.

## Caches and the manager

`ICacheManager.GetCache(name)` hands out the cache with that name:

- A bean implementing `ICache` is the cache under its `Name`. Two beans with one
  name are an error.
- Any other name gets a `MemoryCache` with `MemoryCache.DefaultCapacity` (1024)
  entries, made on first use.

`MemoryCache` keeps at most `Capacity` entries and drops the least recently used
one. Derive a bean from it to pick the capacity. `OnRemoved` is called for
dropped, evicted, cleared and replaced values, outside the cache's lock, on the
thread that removed the value (often a pool thread) and while callers may still
hold it: keep cached values plain data and do not destroy Unity objects there.

```csharp
[Component]
public sealed class ChunkMeshCache : MemoryCache
{
    public ChunkMeshCache() : base("chunk-meshes", 64) { }
}
```

A custom `ICache` (for example a disk cache, or memory in front of a disk) is a
bean like any other. Its members are called from any thread, at the same time.
To replace the manager itself, declare your own `ICacheManager` bean and mark it
`[Primary]`.

Errors thrown by a cache are logged with `GameLog` and do not fail the call: a
failed read runs the method, a failed store or eviction is skipped (like
Spring's `LoggingCacheErrorHandler`).

## Rules shared with all advice

- Only calls through an interface are cached; `this.Method()` is not.
- The caching interceptors are application beans created before the others,
  and so are the caches and the manager they depend on.
- IL2CPP: the editor generates the proxies and the closed adapters for
  `Task<T>` and `Pending<T>` results (`CacheTaskAotHint<T>`,
  `CachePendingAotHint<T>`); see [IL2CPP](il2cpp.md).
