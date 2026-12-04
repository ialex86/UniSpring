# Background computations

[Documentation index](index.md)

Work that runs regularly and costs time — a search, a sort, a decision per
object — belongs off the main thread. `UniSpring.Background` gives it one
place to run: a pool of threads owned by the package and a scheduler that
decides, for every computation, whether to wait for the round in flight, apply
the one that is done, or gather and send the next. The class that does the
work declares what it needs and holds none of that machinery. It is the
counterpart of Spring's `@Scheduled`, `@Async` and `TaskExecutor`, shaped for a
frame loop.

## A computation

```csharp
[Background(Every = 0.25f)]
internal sealed class LampReach : AutowiredMonoBehaviour, IBackground<LampInput, LampOutput>
{
    public bool Gather(LampInput input)   { /* main thread: read the scene into input */ }
    public void Compute(LampInput input, LampOutput output) { /* a pool thread: input -> output */ }
    public void Apply(LampOutput output)  { /* main thread, a later frame: apply */ }
}

internal sealed class LampInput  { public Vector3 Camera; public readonly List<Vector3> Places = new List<Vector3>(); }
internal sealed class LampOutput { public readonly List<bool> Near = new List<bool>(); }
```

| Step | Thread | Rule |
| --- | --- | --- |
| `Gather` | main | The only place that reads live objects and Unity. `false`: no round now; asked again next frame. |
| `Compute` | pool | Reads the input and immutable data, writes the output. No Unity API, no live objects, no mutable statics. |
| `Apply` | main, a later frame | Applies the result. Checking that it is not stale (the object moved on meanwhile) is the computation's own job. |

A computation has at most one round in flight. The next is gathered only after
the last was applied, and no sooner than `Every` real seconds after the last
one started. The main thread never waits for a round: until it is done the
game goes on with the last applied result.

The buffers are made once, before the first `Gather`, and reused — by the
constructor without parameters, or by the computation when it implements
`IBackgroundBuffers<TInput, TOutput>`. Without `KeepOutput` the output handed
to `Apply` belongs to the next round as soon as `Apply` returns. A buffer that
is `IDisposable` is disposed with the computation.

### The attribute

| Parameter | Default | Meaning |
| --- | --- | --- |
| `Every` | 0 | Real seconds between the starts of two rounds; 0: a new round as soon as the last is applied. |
| `Priority` | `Normal` | The pool's queue: `High`, `Normal`, `Low`. |
| `OnFailure` | `Keep` | `Keep`: a failed round is dropped and the next one runs. `Stop`: the computation is removed. |
| `KeepOutput` | `false` | Two outputs, alternated: the applied one stays untouched until the next `Apply`. |
| `Chunk` | 16 | Elements one thread takes in a row (`IBackgroundEach`). |
| `Name` | the class name | The name in logs, profiler markers, statistics and setting overrides. |

A pace that depends on a game setting comes from `IBackgroundPace.Every`. The
pace counts from the start of the last round and is read every frame, so a
change takes effect at once.

### Who is found

- An **application bean** (`[Service]`, `[Component]`) that implements one of
  the forms is found when the container starts, in bean order.
- An **`AutowiredMonoBehaviour`** joins when it is injected and leaves at the
  first step after Unity destroyed it; a disabled one starts no rounds (one in
  flight is still applied). It writes no registration
  code. It joins before `OnDependenciesInjected`; its buffers are made later,
  at the first `Gather`.
- **Anything else** (a Scene bean, a plain object) is added through
  `IBackgroundRegistry.Add(computation)`, which returns the `IDisposable` that
  removes it — as `ITickRegistry` does for ticks.

Removing a computation never waits on the main thread: its round in flight is
cancelled and never applied, and the computation is released once that work has
ended (at a later step).
A computation that implements `IBackgroundReleased` is then told
(`OnReleased`, main thread): no work of it runs any more. That is where it
frees what its rounds used. A component is told at the first step after Unity
destroyed it, so native arrays are freed in `OnReleased`, **not in
`OnDestroy`**, where a round may still be in flight; an application bean frees
them there too, not in its `ILifecycle.Stop`, which runs before the scheduler
stops.
The attribute and the interface are both required: one without the other is an
error that names the class.

## Over elements

When the work is the same for every element, the scheduler splits it:

```csharp
[Background(Chunk = 6)]
[Service]
internal sealed class DriverMinds : IBackgroundEach<TrafficInput, TrafficOutput, DriverMind>
{
    public bool Gather(TrafficInput input) { /* the snapshot, and whose turn it is */ }
    public int Count(TrafficInput input, TrafficOutput output) { /* size the output; how many elements */ }
    public DriverMind CreateWorker() => new DriverMind();   // one per thread, reused
    public void Compute(TrafficInput input, TrafficOutput output, int index, DriverMind worker) { /* one element */ }
    public void Apply(TrafficOutput output, RoundReport report) { /* skip report.Failed(index) */ }
}
```

`Count` runs on the main thread and is the place to size the output: the
threads write its elements side by side and cannot grow it. An exception in
one element fails that element only — it is in the report, counted and logged —
and the round is still applied. A worker context exists per slot
(`IBackgroundParallel.Slots`, the machine's cores), made on the main thread.

A `Compute` that works in several passes uses the injected
`IBackgroundParallel`:

```csharp
public void Compute(PlanInput input, PlanOutput output)
{
    m_Parallel.For(input.Leaders, 16, m_PlanLeader);     // (index, worker) => ...
    m_Parallel.For(input.Followers, 16, m_PlanFollower);
}
```

`For` splits the loop over the same pool, the calling thread takes part, and
it returns when every index is done; the first exception is rethrown. `worker`
is below `Slots`. It is for a `Compute` running on the pool: on any other
thread it throws (in inline mode it runs in place). Keep the delegates in
fields — a lambda written at the call allocates every round.

## Unity jobs

A computation over native arrays keeps its jobs:

```csharp
[Background(Every = 0.2f)]
internal sealed class PropCuller : AutowiredMonoBehaviour, IBackgroundJob
{
    public bool Gather() { /* main thread */ }
    public JobHandle Schedule() { /* main thread: schedule the Burst jobs */ }
    public void Apply() { /* main thread, once they are done */ }
}
```

The arrays are the computation's own. The scheduler completes the handle
before the computation is released: free them in
`IBackgroundReleased.OnReleased`. Burst jobs run on
Unity's job workers, not on the package's pool — the two cannot be one pool,
but `jobWorkers` in the settings sets the size of Unity's from the same place.
`IBackgroundRegistry.Once(jobs, done)` calls `done` on the main thread when a
one-off set of jobs is through. If shutdown starts first, `done` is not called:
the caller retains responsibility for disposing its native resources. Use
`IBackgroundRegistry.Once(jobs, done, cleanup)` when native buffers
must be released after shutdown: `done` runs only on a normal frame, and
`cleanup` runs after Complete on the main thread if shutdown wins, potentially
in a later PlayerLoop frame. `cleanup` must not use the stopped container.

## One-off work: `[Async]`

```csharp
public interface IFrameBuilder
{
    Pending<Frame> Make(FrameRequest request);
}

[Service]
internal sealed class FrameBuilder : IFrameBuilder
{
    [Async(Priority = BackgroundPriority.Low)]
    public Pending<Frame> Make(FrameRequest request) => Pending.Of(Build(request));   // a pool thread
}

// the caller, on the main thread:
m_Builder.Make(request).Then(frame => Put(frame)).Catch(failure => Fallback());
```

The caller gets the `Pending<T>` at once; the body runs on the pool and
`Then` / `Catch` are called on the main thread by the scheduler's step.
`Discard()` drops the result: work that has not begun never does, and nothing
is called. A failure nobody caught is logged. When the container stops before
the body ran (or a call comes after it stopped), the result is cancelled:
`IsCancelled`, with an `OperationCanceledException` as its `Failure` — never
left waiting, never thrown at the caller.
Admission and callback delivery close at the beginning of shutdown. Running
work may finish later, but cancellation is terminal and no `Then` / `Catch`
registered for a stopped container runs. Registration after shutdown does not
retain callback delegates. `Discard` suppresses the result separately; an
`OperationCanceledException` thrown by the body also counts as cancellation.
If the body returns an unfinished inner pending result, the outer follows it.
Linking observes a terminal outcome or subscribes atomically. Success, failure
and cancellation propagate independently of user callbacks; cycles fail with
`InvalidOperationException`. A discard before the inner result terminates
cancels its followers; discard after termination suppresses local delivery
only and does not change the outcome already published to followers. Shutdown
cancels waiting results and suppresses local delivery without suppressing
internal completion of other results. A throwing user callback is logged and
does not prevent the other callbacks from running.

- It is advice, like `[Transactional]`: only calls through the bean's interface
  are intercepted, a call the bean makes to itself is not, and on IL2CPP it
  works through the generated proxies (run **Tools > UniSpring > Generate
  IL2CPP Proxies**). A method that does not return `Pending<T>` is refused when
  the bean is created. `T` is a class.
- When `[Async]` and `[Transactional]` advise the same method, `[Async]` is
  outermost: the transaction opens on the thread that runs the body, commits
  when that body returns normally, and rolls back on a thrown exception by default.
  `RollbackOnError = false` explicitly commits despite an error. A nested transactional call joins the same flow.
  The returned `Pending<T>` is *not* part of the transaction: a later failure
  of an inner Pending or a caller's `Discard` cannot undo a body already
  committed. If cancellation occurs while a body is running, its transaction
  still finishes after that body returns; only delivery of the result is
  cancelled. Custom scope interceptors ordered before `[Async]` are rejected
  at bean creation because their scope would close before the body executes.
- The arguments are read on the pool thread: do not change them after the call.
- A call allocates. It is for work done once in a while, never for something
  asked every frame — that is a `[Background]` computation.

## The pool and its settings

Every `Compute`, every chunk and every `[Async]` body runs on one pool. Its
threads are the package's own (named `UniSpring background N`), started when
the first work arrives and ended with the container. Game code starts no
threads of its own: no `Task.Run`, `Parallel.For`, `ThreadPool` or
`new Thread`.

The settings are one object, `BackgroundSettings`, read from
`Resources/UniSpring/Background` when that file exists:

| Key | Default | Meaning |
| --- | --- | --- |
| `workers` | 0 | Threads of the pool; 0: the cores minus two, one at least. Never more than the cores. |
| `threadPriority` | `BelowNormal` | A `System.Threading.ThreadPriority` name. |
| `mode` | `background` | `inline`: everything on the main thread, at once. |
| `jobWorkers` | -1 | Unity's job worker threads; -1: left alone. |
| `lowEvery` | 8 | Target interval in hand-outs for the low queue; when both lower queues are overdue, the longer-waiting queue wins, with a reserved turn for high. |
| `normalEvery` | 4 | Target interval in hand-outs for the normal queue; neither high nor low can indefinitely starve it. |
| `frameBudgetMs` | 0 | Soft elapsed-time budget in milliseconds for scheduler work on the main thread; 0: no limit. High-priority work, at least one regular work unit and one pending delivery can exceed it. Callbacks and individual work units are not preempted. |
| `failureReportSeconds` | 10 | A failing computation is reported at most once in this time. |
| `stallWarnSeconds` | 2 | A round in flight longer than this is warned about once; 0: never. |
| `shutdownTimeoutSeconds` | 5 | One common deadline for intentional shutdown waits; 0: do not wait. Invalid or negative values also mean 0. Running user code cannot be forcibly interrupted. |
| `overrides` | none | Per computation name: `every`, `priority`, `enabled`. |

`IBackgroundSettings.Current` returns a copy and `Apply(settings)` puts a new
one in force while the game runs — a settings screen changes the thread count
this way. Rounds in flight are not lost: surplus threads end after the work
they are on, and a switch to `inline` waits for the rounds on the pool and
applies them in the next step. `enabled = false` rests a computation without
removing it.

**The frame.** The scheduler steps first in the Update phase, before any
script's `Update`: results are in place before anything reads them, and the
new rounds run while the main thread does the rest of the frame. With
`frameBudgetMs` set, work beyond the soft budget waits for later frames.
The next step resumes at the first deferred computation (or the next one
if it already made progress). At least one eligible regular work unit is
allowed to progress even if other work spent the budget. A `High` computation
is never put off: keep `High` for a few small ones. Retiring and one-off work
consume elapsed time; with a budget each phase processes at most one item per
frame, rotating unfinished entries to the back.
`[Async]` callbacks share the remaining budget; at least one delivery is
allowed each frame. `FlushJobs` can also overrun the soft limit; it is not
preempted. Time is real time: rounds
go on while `Time.timeScale` is 0.

**Inline mode** runs gather, compute and apply in one step on the main thread
(chunks one after another) and gives the same result for the same input. It is
forced on platforms without threads (WebGL).

## Failures

An exception in any step is caught by the scheduler and never reaches the
frame loop or the other computations.

- `Keep` (default): the round is dropped and not applied; the computation
  goes on with its last result and its next round.
- `Stop`: the computation is removed; when it implements `IBackgroundStopped`
  its `OnStopped(exception)` runs on the main thread — the place to switch to
  a fallback.
- Reports go through `GameLog.Error`, at most one per computation in
  `failureReportSeconds`; the next report says how many were skipped.

`IBackgroundRounds`, injected, gives a computation the rest:

| Call | For |
| --- | --- |
| `Discard(this)` | The round in flight must not be applied (the world it was gathered from is gone). |
| `Request(this)` | Start a round as soon as possible, not waiting for the pace. |
| `SinceApplied(this)` | Seconds since a round was last applied — to switch to a cheap fallback when the pool is late. |
| `IsCancelled(this)` | From `Compute`: the round is not wanted any more; return early. |

Stopping is cooperative: nothing interrupts a thread. When the container
stops, every round is cancelled and waited for within
`shutdownTimeoutSeconds` — Unity jobs too (watched, then completed); what was
still running is named in a warning and not released at shutdown. Finite late
work is polled and released from the PlayerLoop on a later main-thread frame,
even without a live container. A truly stuck job retains the resources needed
to complete safely. The timeout limits infrastructure waits, not arbitrary
user callbacks, GC or OS scheduling.

## Statistics

`IBackgroundStats` (read on the main thread, allocation-free) gives per
computation the rounds, the last and smoothed milliseconds of gather, compute
and apply, the latency of a round in frames, failures, deferred applies and
the time since the last apply; and for the pool its workers, live threads,
queue lengths and busy share. Each step also has a profiler marker:
`Background.Gather <Name>`, `Background.Compute <Name>`,
`Background.Apply <Name>`.

## Testing

`UniSpring.Background.Testing` (compiled with `UNITY_INCLUDE_TESTS`) has
`BackgroundTestHarness`: the scheduler without a container and without the
player loop.

```csharp
using (var harness = new BackgroundTestHarness())
{
    var minds = new DriverMinds(brain, roads, scene);
    harness.Add(minds);

    harness.Pump();                      // inline: gather, compute and apply in one frame

    harness.Delay = 2;                   // a round is applied two frames after it started
    harness.Hold = true;                 // the workers never answer: the fallback path
    harness.Pump(10, secondsEach: 0.1);  // the clock is the test's
}
```

It runs inline by default; pass settings with `mode = "background"` and use
`PumpUntil` to test on the real pool. `Destroy(target)` and
`SetActive(target, false)` stand in for a destroyed or disabled component.
Hand `harness.Rounds`, `harness.Parallel` and `harness.Settings` to the code
under test where it asks for those interfaces.

## Limits

- A computation is a class: its type parameters (`TInput`, `TOutput`,
  `TWorker`, the `T` of `Pending<T>`) are reference types.
- Only application beans and injected `AutowiredMonoBehaviour`s join on their
  own; a Scene bean adds itself through the registry.
- The scheduler lives on the container's thread. `IsCancelled`,
  `IBackgroundParallel.For` and the members of `Pending<T>` are the calls that
  are safe elsewhere.
- Main-thread registry/settings calls are not concurrently safe with Stop;
  they belong on the container's owning thread. Async admission, Pending
  completion/cancellation/registration and worker cancellation use synchronized
  state. A stopped container does not invoke new user callbacks. Neither
  cancellation nor a shutdown timeout interrupts already-running user code.
- In the editor outside Play mode nothing steps the scheduler; tests use the
  harness.
- IL2CPP: the buffers are made by reflection — the generated `link.xml` keeps
  them, and `[Async]` needs the generated proxies. See [IL2CPP](il2cpp.md).

See [execution infrastructure](execution.md) for named FIFO queues and the main-thread dispatcher.
