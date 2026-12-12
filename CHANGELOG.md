# Changelog

All notable changes to this package are documented in this file.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and the project follows [Semantic Versioning](https://semver.org/).

## [0.7.0] - 2026-12-12

### Added
- `UniSpring.Caching`: Spring-style `[Cacheable]` and `[CacheEvict]` advice for plain, `Task<T>` and
  `Pending<T>` results, with argument keys (`Key`/`Keys`), `Sync` sharing of a miss, `AllEntries` and
  `BeforeInvocation`.
- `ICache`, `ICacheManager` and `MemoryCache` (thread-safe LRU with `OnRemoved`); `ICache` beans are named
  caches, other names get a `MemoryCache`.
- IL2CPP: generated AOT hints for cached `Task<T>` and `Pending<T>` results; `link.xml` keeps
  `UniSpring.Caching`.
- Caching documentation and EditMode tests.

### Changed
- `Pending<T>` gained internal end hooks, sharing and already-done results delivered by the scheduler, used by
  the caching advice; calls without caching behave as before.

### Verification
- Unity 6000.6.6f1, EditMode in a host project (NoLegal): Caching 14/14, Background 127 passed and 1 skipped
  (as before). In that host two `GeneratedProxyTests` that compile an assembly in the editor failed with an
  editor-internal `InvalidOperationException` from `EditorCompilation.IsAnyAssemblyBuilderCompiling`, unrelated to
  caching; the package's own `Tests~/run-tests.sh` was not run.
- IL2CPP smoke not run for this release.

## [0.6.1] - 2026-12-04

### Fixed
- Preserve Task status and all fault exceptions across AOP adapters.
- Detect recursive lock acquisition and recursive SingleFlight calls.
- Harden cancellation, queue admission and container shutdown.
- Fix IL2CPP smoke project directory creation.

### Added
- Composite synchronization and SingleFlight keys.
- Lock acquisition timeouts and concurrency diagnostics.
- Independent SingleFlight consumer cancellation.
- Background queue capacity, backpressure and overflow policies.
- Latest-operation coalescing for background queues.
- Main-thread execution diagnostics and explicit queue dispatch.
- Editor and AOT validation of execution attributes.
- Regression tests and performance benchmarks.

### Changed
- Transactions now roll back on error by default.
- SingleFlight separates consumer cancellation from producer lifetime.
- KeyedSubscriptions uses copy-on-write subscriber snapshots.

### Performance
KeyedSubscriptions benchmark, 100,000 publications, Unity Editor Mono:

- Execution time: 25.83 ms -> 10.62 ms (2.43x faster).
- Allocations: 9,603,330 -> 1,120 bytes (99.988% reduction).

### Verification
- Unity 6000.6.6f1.
- EditMode: 359 passed, 0 failed, 1 skipped.
- IL2CPP high-stripping smoke: 37/37 passed.

## [0.6.0] - 2026-12-04

### Added
- AsyncLock and KeyedLock for coordinated execution
- Synchronized attribute for method-level synchronization
- SingleFlight for in-flight deduplication of async operations
- Sequential and named background queues with proper handling
- MainThreadDispatcher and MainThread attribute for main thread delivery
- AsyncScope and LatestOperation for managing async operations
- KeyedSubscriptions and SubscriptionScope for subscription management
- Transaction lifecycle extensions

### Fixed
- Background workers start without inheriting the submitting flow's ExecutionContext.
- Execution: preserve the original task fault status and all exceptions in `SingleFlight`; reject async-void dispatcher actions and boxed awaitables in sequential queue results.
- Clarify that unkeyed synchronized methods share their own group, not a lock covering every explicitly keyed method.

## [0.5.2] - 2026-12-03

### Fixed

- Background: completed Unity jobs transfer native-container ownership with `Complete` before Apply, reuse or release; removed rounds never apply. Late rounds release on a later main-thread PlayerLoop step after shutdown.
- Background: shutdown closes `[Async]` admission and delivery before waiting, cancels outstanding results without callbacks on a stopped container, and uses one timeout across the stop phases. Queued chunk copies can be withdrawn without releasing running worker contexts.
- Background: a target cannot be registered while its earlier round retires. Priority queues reserve turns for all three levels; frame maintenance and pending deliveries use a soft budget.
- IL2CPP: editor-generated AOT hints compile closed `[Async]` result factories for user types; the macOS high-stripping player smoke exercises the proxy and two result types, including one from another asmdef.
- Background: `[Async]` is ordered outside scope/transaction advice so the boundary covers the body on its execution thread; an incompatible earlier custom scope interceptor is rejected. Reentrant and shutdown callback paths release queued references without allocations on the common single-callback delivery path.
- Background: completed one-off jobs and retired computations use FIFO queues instead of per-item front removal. Real EditMode-driven Play sessions with Domain Reload disabled and deterministic 120,000-operation stress runs exercise shutdown/reinitialization.

- Background: reentrant shutdown defers release until Gather/Compute/Schedule/Apply returns; nested Pending results publish their terminal state independently of callback delivery, with atomic linking and cycle detection.

### Changed

- Background: an idle scheduler no longer reads the clock, copies the stepping list or touches the delivery queue; the frame budget is converted once per settings change rather than on every step.

### Removed

- Background: the `applyBudgetMs` alias (`frameBudgetMs` is the only setting).
- Logging: file-name-only level keys and automatic stripping of legacy hand-written source prefixes; use full source/scope keys and pass an unprefixed message body.

## [0.5.2] - 2026-12-03

### Fixed

- Background: completed Unity jobs transfer native-container ownership with `Complete` before Apply, reuse or release; removed rounds never apply. Late rounds release on a later main-thread PlayerLoop step after shutdown.
- Background: shutdown closes `[Async]` admission and delivery before waiting, cancels outstanding results without callbacks on a stopped container, and uses one timeout across the stop phases. Queued chunk copies can be withdrawn without releasing running worker contexts.
- Background: a target cannot be registered while its earlier round retires. Priority queues reserve turns for all three levels; frame maintenance and pending deliveries use a soft budget.
- IL2CPP: editor-generated AOT hints compile closed `[Async]` result factories for user types; the macOS high-stripping player smoke exercises the proxy and two result types, including one from another asmdef.
- Background: `[Async]` is ordered outside scope/transaction advice so the boundary covers the body on its execution thread; an incompatible earlier custom scope interceptor is rejected. Reentrant and shutdown callback paths release queued references without allocations on the common single-callback delivery path.
- Background: completed one-off jobs and retired computations use FIFO queues instead of per-item front removal. Real EditMode-driven Play sessions with Domain Reload disabled and deterministic 120,000-operation stress runs exercise shutdown/reinitialization.

- Background: reentrant shutdown defers release until Gather/Compute/Schedule/Apply returns; nested Pending results publish their terminal state independently of callback delivery, with atomic linking and cycle detection.

### Changed

- Background: an idle scheduler no longer reads the clock, copies the stepping list or touches the delivery queue; the frame budget is converted once per settings change rather than on every step.

### Removed

- Background: the `applyBudgetMs` alias (`frameBudgetMs` is the only setting).
- Logging: file-name-only level keys and automatic stripping of legacy hand-written source prefixes; use full source/scope keys and pass an unprefixed message body.

## [0.5.1] - 2026-12-03

### Fixed

- Background: removing a computation (a destroyed component, a disposed
  registration) no longer waits on the main thread for its round in flight —
  up to the shutdown timeout before. The round is cancelled and the
  computation is released (`IBackgroundReleased`) at a later step, once its
  work has ended.
- Background: an `[Async]` call the pool dropped when the container stopped,
  or one made after that, ends cancelled (`Pending<T>.IsCancelled`, an
  `OperationCanceledException`) instead of waiting forever or throwing.
- Background: Unity jobs are waited for within `shutdownTimeoutSeconds` like
  the rest (the handle is watched, then completed), one-off jobs included.
- Background: a steady stream of `High` work no longer starves `Normal` work:
  the normal queue goes first once it has waited `normalEvery` (4) hand-outs.
- Background: the frame budget covers all of the scheduler's main-thread work
  — `Gather`, `Apply` (and inline `Compute`) and `[Async]` callbacks — and the
  next step starts at the first computation it put off, so none is always
  last. The setting is now `frameBudgetMs`; `applyBudgetMs` is still read.
  `High` computations stay outside the budget.

## [0.5.0] - 2026-12-03

### Added

- Background computations (`UniSpring.Background`): a class with
  `[Background]` and one of `IBackground<TInput, TOutput>`,
  `IBackgroundEach<TInput, TOutput, TWorker>` or `IBackgroundJob` is run in
  rounds — gathered on the main thread, computed on one shared pool of threads
  (or as Unity jobs), applied on a later frame. Application beans are found by
  the container; an `AutowiredMonoBehaviour` joins when it is injected and
  leaves when it is destroyed; `IBackgroundRegistry` adds anything else. The
  scheduler steps first in the Update phase and never waits for a round.
- One pool for all of it, with three priorities, and one settings object
  (`BackgroundSettings`, `Resources/UniSpring/Background`): threads, their
  priority, inline mode, Unity's job workers, the apply budget of a frame,
  failure reports, per-computation overrides. `IBackgroundSettings` changes
  them while the game runs.
- `[Async]` and `Pending<T>`: a bean method whose body runs once on the pool;
  `Then` / `Catch` are called on the main thread.
- `IBackgroundRounds` (discard, request, time since the last apply, cancelled),
  `IBackgroundParallel.For` for a compute in several passes, `IBackgroundStats`
  and profiler markers per computation, failure policies (`Keep`, `Stop` with
  `IBackgroundStopped`), `IBackgroundReleased` to free what the rounds used
  once no work of a computation runs any more.
- `UniSpring.Background.Testing`: `BackgroundTestHarness`, the scheduler
  without a container or a player loop, for unit tests.
- `IAutowireListener`: an application bean told about every object injected
  through `ApplicationContext.Autowire`.
- `link.xml` also keeps `[Background]` computations that are not beans and
  their buffer types.

## [0.4.0] - 2026-11-24

### Fixed

- Transactions: entering a boundary and registering early-event completion
  check and join the transaction in one step, so a transaction that ends
  meanwhile is never joined or mistaken for committed.
- File store: a damaged journal is moved with the documents it prepared to
  `.recovery/<step>/` instead of losing them; a file the system cannot check
  is no longer taken for a missing one during recovery; a completed journal
  clears the recovery state even when the next step fails, and its steps are
  not written a second time (the backups stay); step ids never repeat those of
  an earlier run.
- Ticks: the player-loop entries are installed by a pure function, tested to
  never duplicate them across sessions without a domain reload.

### Added

- IL2CPP: the proxies behind `[Transactional]`, custom interceptors,
  `[Repository]` and `[Catalog]` are generated in the editor into
  `UniSpring.Generated.cs` per assembly (compiled into IL2CPP players only),
  with AOT hints for enum-keyed strategy registries; an IL2CPP build with
  stale files stops before it starts; **Tools > UniSpring > Generate IL2CPP
  Proxies**. `Tests~/il2cpp-smoke.sh` builds and runs a macOS IL2CPP player.
- `link.xml` also keeps the stored types of repositories and catalogs, the
  records and domain types of mappers and validators, listener events,
  `[ConfigurationProperties]` classes and the generated proxies (High
  stripping removed members that queries and serializers read).
- Persistent Shop sample: the getting-started walkthrough as a compiled sample
  with EditMode tests; CI builds and tests it and checks it matches the page.
- `FileDocumentStore.RecoveryPending`; `IsIdle` and `WaitForDisk` report false
  while a committed journal waits to be completed, and the writer retries it
  without waiting for a new write.

## [0.3.1] - 2026-11-24

### Fixed

- Events: the listener route cache is thread-safe; events published while the
  container builds are delivered in order, and `[AfterCommit]` listeners get
  them only if their transaction commits; advised listeners are called
  through their proxies.
- Transactions: a commit that throws drops the after-commit work; a dispose
  that throws still ends the boundary; tasks that outlive a transaction no
  longer register work into it.
- A transaction dropped by `DeleteAll` throws on `Commit` (file and in-memory
  stores).
- File store: journals are published atomically; a journal the disk cannot
  read is kept, a damaged one is renamed to `.corrupt`; opening the store on a
  disk that refuses to complete a journal no longer throws; closing drains on
  one thread within one overall timeout; a failure of an earlier journal no
  longer marks later steps as saved; `HasDocuments` no longer misses a change
  landing while it looks.
- Lifecycle: transient beans are not created to be started; disposing the
  container while it disposes does nothing more.
- Ticks: removing a registration never removes a bean or another equal object.
- Strategy registries: one built for an interceptor's dependencies (before AOP
  is ready) is not cached, so later consumers get proxied strategies; the
  scope that builds a registry owns and disposes its transient strategies.
- Catalogs: `All` and `Ids` are read-only; two mappers for one type are an
  error; default `ScriptableObject` settings are destroyed with the container.

## [0.3.0] - 2026-11-24

### Added

- `ILifecycle`: start and stop hooks for application beans; the container can
  be injected as `ApplicationContext`.
- `IEventPublisher` and `IEventListener<T>`: application events between beans,
  with subscriptions for objects the container does not own, and
  `[AfterCommit]` / `TransactionSynchronization.AfterCommit` for delivery after
  the transaction commits.
- `ITickable`, `ILateTickable`, `IFixedTickable` and `ITickRegistry`: beans
  ticked by Unity's player loop in bean order, without MonoBehaviour hosts.
- `[Profile]` and `ContextOptions`: beans chosen by active profiles
  (`Editor`/`Player`, `Development`, `UNISPRING_PROFILES`).
- `[Catalog]` interfaces over `ICatalog<T>`: read-only game data from
  `Resources`, checked at start; `[ConfigurationProperties]` settings classes
  from text assets or ScriptableObjects; `IResourceSource`.
- Strict reads: `IDocument<T>.Read()` and `IRepository<T>.Read(id)` return
  `LoadResult<T>` (Missing, Found, Damaged, Unreadable, Invalid); a save over a
  document found broken throws `DocumentDamagedException`.
- `FileDocumentStore.LostChanges`.

### Changed

- A rollback inside a joined transaction marks the whole transaction
  rollback-only: the outermost commit saves nothing and throws.
- `ExistsBy` and single-result `FindBy` stop at the first match.

### Fixed

- A retry after a refused journaled step could rewrite or delete the committed
  journal; committed journals are now completed before anything new is
  prepared, under step ids that are never reused.
- `WaitForDisk` and `IsIdle` reported success after changes were left out on
  close.
- A new-game clear could delete a document written by another thread after the
  clear began.
- A migration record read from its backup now logs that migrations may run
  again.

## [0.2.0] - 2026-11-24

### Added

- `UniSpring.Data`: Spring Data-style repositories for game saves. `[Repository]`
  interfaces deriving from `IRepository<T>` or `IDocument<T>` are implemented by
  the container, with query methods by name (`FindBy`, `CountBy`, `ExistsBy`,
  `DeleteBy`). Pluggable `IDocumentSerializer`, `IRecordMapper<TDomain, TRecord>`,
  `IDocumentValidator<T>`, numbered `IMigration`s with a separate migration
  record, the `IDocumentStore` port, `InMemoryDocumentStore` and `DocumentData`
  for tests. Repositories need Mono.
- `FileDocumentStore`: documents in files, written on a background thread,
  with atomic replaces, backups and checksums, journaled transactions with
  crash recovery, ordered retries on a refusing disk and synchronous writes
  after `Close`, which saves what the disk takes when one step keeps failing.
  `FileDocumentStore.Install` registers it in a container.
- `IDocumentReset`: clear the saves for a new game (`DeleteAll`,
  `HasDocuments`, `Subscribe`), implemented by both stores.
- `IContractProvider`: a DI extension point for beans made on demand.

## [0.1.0] - 2026-11-24

### Added

- Spring-like dependency injection: `[Service]`, `[Component]`, `[Strategy]`,
  `[Autowired]`, `[Primary]`, `[Order]`, `[PostConstruct]`, lifetimes and scopes.
- `ApplicationContext` and `RuntimeContext` with application and scene scopes.
- `ApplicationContext.Build(IEnumerable<Type>)` for an explicit component list,
  in addition to assembly scanning.
- `AutowiredMonoBehaviour` for Unity components.
- `StrategyRegistry<TKey, TStrategy>` for keyed strategies.
- `UniSpring.Transactions`: `[Transactional]` advice over `ITransactionManager`
  and `ITransaction`, with async support and an optional rollback on error.
- `ScopeInterceptor.Complete` hook, so an interceptor can commit or roll back
  when the advised call ends.
- Optional `ModuleBoundaryOptions` for the `*.Api` module-boundary rule.
- `GameLog` facade with `Debug`, `Info`, `Warn`, `Error`, lazy messages,
  exception entries, per-source levels and `logging.properties` configuration.
- Multiple `ILogSink` implementations with per-source routing through `sinks`
  and `sinks.<source>`, `[LogSink]` metadata and the combined
  `[LogSinkService]` stereotype.
- Sink failure isolation: a throwing sink is reported and skipped without
  breaking the other sinks.
- Unity log sink and editor logging bootstrap.
- `logging.properties` applies from the first log entry, before or without a
  container; lookup in `persistentDataPath`, `StreamingAssets` and a
  `Resources` text asset (for Android and WebGL).
- Generated `link.xml` (`IUnityLinkerProcessor`) that keeps beans and
  autowired types through managed code stripping.
- `RuntimeContext.IsScannedByDefault`: editor and test assemblies are
  recognized by a whole name segment.
- The container and its scene scopes are disposed when the application quits;
  `RuntimeContext.IsShutDown`.
- `ITransactionManager.Run` / `RunAsync`: the transaction advice as a plain
  call, for IL2CPP and code the attribute cannot reach.
- Hardening: a bean whose `[PostConstruct]` fails is disposed; `async void`
  is refused in `[PostConstruct]`, advice and `Run`; a commit or dispose
  failure no longer hides the original exception; `RuntimeContext` refuses
  re-entrant access while it builds; log backends can be removed in any
  order; a warning when an advised bean is handed out before AOP is ready.
- EditMode tests and a `Basic Setup` sample.
- `AGENTS.md` with the architecture conventions for AI-assisted development.
