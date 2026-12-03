using System;
using System.Collections.Generic;
using System.Threading;
using UniSpring.Background.Testing;
using UniSpring.Logging;
using UniSpring.Logging.Domain;
using UniSpring.Logging.Services;

namespace UniSpring.Background.Tests
{
    /// <summary>Keeps what the mechanism logs, so a test can read it (and an expected error does not fail the test).</summary>
    internal sealed class CaptureLog : IGameLogger, IDisposable
    {
        private readonly IGameLogger m_Previous;
        public readonly List<string> Lines = new List<string>();

        public CaptureLog()
        {
            m_Previous = GameLog.InstallBackend(this);
        }

        public void Dispose() => GameLog.RestoreBackend(this, m_Previous);

        public int Count(string level)
        {
            lock (Lines)
            {
                var count = 0;
                foreach (var line in Lines)
                    count += line.StartsWith(level, StringComparison.Ordinal) ? 1 : 0;
                return count;
            }
        }

        public string Last(string level)
        {
            lock (Lines)
            {
                for (var index = Lines.Count - 1; index >= 0; index--)
                {
                    if (Lines[index].StartsWith(level, StringComparison.Ordinal))
                        return Lines[index];
                }
            }

            return null;
        }

        private void Add(GameLogLevel level, object message, Exception exception)
        {
            lock (Lines)
                Lines.Add(level.ToString().ToUpperInvariant() + " " + message + (exception != null ? " :: " + exception.Message : ""));
        }

        public void Reload()
        {
        }

        public bool IsEnabled(GameLogLevel level, string source) => true;

        public void Log(GameLogLevel level, string source, object message, object context = null) => Add(level, message, null);

        public void Log(GameLogLevel level, string source, Func<object> messageFactory, object context = null)
            => Add(level, messageFactory(), null);

        public void Log(GameLogLevel level, string source, object message, Exception exception, object context = null)
            => Add(level, message, exception);

        public void LogException(string source, Exception exception, object context = null)
            => Add(GameLogLevel.Error, "", exception);
    }

    internal sealed class NumberInput
    {
        public int Value;
        public int Count;
    }

    internal sealed class NumberOutput : IDisposable
    {
        public int Value;
        public int[] Values = new int[0];
        public int[] Slots = new int[0];
        public bool Disposed;

        public void Dispose() => Disposed = true;
    }

    /// <summary>Doubles a number: the plain form, with everything a test may want to turn on.</summary>
    [Background]
    internal class Doubler : IBackground<NumberInput, NumberOutput>
    {
        public int Next = 1;
        public bool Skip;
        public bool ThrowInGather;
        public bool ThrowInCompute;
        public bool ThrowInApply;
        public int ApplySleepMs;
        public bool Record = true;
        public int Gathers;
        public int Computes;
        public int Applies;
        public int Applied;
        public int ComputeThread;
        public NumberOutput LastOutput;
        public readonly List<NumberOutput> Outputs = new List<NumberOutput>();
        public Action OnApply;
        public Action OnGather;
        public ManualResetEventSlim Gate;

        public virtual bool Gather(NumberInput input)
        {
            Gathers++;
            OnGather?.Invoke();
            if (ThrowInGather)
                throw new InvalidOperationException("gather");
            if (Skip)
                return false;
            input.Value = Next;
            return true;
        }

        public void Compute(NumberInput input, NumberOutput output)
        {
            Interlocked.Increment(ref Computes);
            ComputeThread = Thread.CurrentThread.ManagedThreadId;
            if (Gate != null)
                Gate.Wait();
            if (ThrowInCompute)
                throw new InvalidOperationException("compute");
            output.Value = input.Value * 2;
        }

        public void Apply(NumberOutput output)
        {
            Applies++;
            if (ApplySleepMs > 0)
                Thread.Sleep(ApplySleepMs);
            if (ThrowInApply)
                throw new InvalidOperationException("apply");
            Applied = output.Value;
            LastOutput = output;
            if (Record)
                Outputs.Add(output);
            if (OnApply != null)
                OnApply();
        }
    }

    [Background(Every = 1f)]
    internal sealed class SlowDoubler : Doubler
    {
    }

    [Background(Priority = BackgroundPriority.High)]
    internal sealed class UrgentDoubler : Doubler
    {
    }

    [Background(KeepOutput = true)]
    internal sealed class KeepingDoubler : Doubler
    {
    }

    [Background(Name = "Lamps")]
    internal sealed class NamedDoubler : Doubler
    {
    }

    [Background(OnFailure = BackgroundFailure.Stop)]
    internal sealed class StoppingDoubler : Doubler, IBackgroundStopped
    {
        public Exception StoppedWith;

        public void OnStopped(Exception failure) => StoppedWith = failure;
    }

    [Background]
    internal sealed class OwningDoubler : Doubler, IBackgroundReleased
    {
        public int Released;
        public bool OutputWasDisposedFirst;

        public void OnReleased()
        {
            Released++;
            OutputWasDisposedFirst = LastOutput != null && LastOutput.Disposed;
        }
    }

    [Background]
    internal sealed class PacedDoubler : Doubler, IBackgroundPace
    {
        public float Pace = 5f;

        public float Every => Pace;
    }

    internal sealed class Unmarked : IBackground<NumberInput, NumberOutput>
    {
        public bool Gather(NumberInput input) => false;

        public void Compute(NumberInput input, NumberOutput output)
        {
        }

        public void Apply(NumberOutput output)
        {
        }
    }

    internal sealed class Scratch
    {
        public int Used;
    }

    /// <summary>Squares the indices: the form over elements.</summary>
    [Background(Chunk = 4)]
    internal sealed class Squares : IBackgroundEach<NumberInput, NumberOutput, Scratch>
    {
        public int Elements = 100;
        public int FailAt = -1;
        public int MostRounds = int.MaxValue;
        public bool Copy = true;
        public int Rounds;
        public int Workers;
        public int Applies;
        public RoundReport Report;

        /// <summary>Copies taken in Apply: the output itself is the next round's as soon as Apply returns.</summary>
        public int[] Values = new int[0];
        public int[] Slots = new int[0];
        public readonly List<Scratch> Made = new List<Scratch>();

        public bool Gather(NumberInput input)
        {
            if (Rounds >= MostRounds)
                return false;
            Rounds++;
            input.Count = Elements;
            return true;
        }

        public int Count(NumberInput input, NumberOutput output)
        {
            if (output.Values.Length < input.Count)
            {
                output.Values = new int[input.Count];
                output.Slots = new int[input.Count];
            }

            Array.Clear(output.Slots, 0, output.Slots.Length);
            return input.Count;
        }

        public Scratch CreateWorker()
        {
            Workers++;
            var scratch = new Scratch();
            Made.Add(scratch);
            return scratch;
        }

        public void Compute(NumberInput input, NumberOutput output, int index, Scratch worker)
        {
            if (index == FailAt)
                throw new InvalidOperationException("element");
            Interlocked.Increment(ref worker.Used);
            Interlocked.Increment(ref output.Slots[index]);
            output.Values[index] = index * index;
        }

        public void Apply(NumberOutput output, RoundReport report)
        {
            Applies++;
            Report = report;
            if (!Copy)
                return;
            Values = (int[])output.Values.Clone();
            Slots = (int[])output.Slots.Clone();
        }
    }

    /// <summary>Sums in two passes with the parallel loop.</summary>
    [Background]
    internal sealed class TwoPass : IBackground<NumberInput, NumberOutput>
    {
        private readonly IBackgroundParallel m_Parallel;
        private readonly int[] m_First = new int[200];
        private readonly int[] m_Second = new int[200];
        private readonly Action<int, int> m_PassOne;
        private readonly Action<int, int> m_PassTwo;
        public int Applied;
        public int Applies;
        public int MostWorker;

        public TwoPass(IBackgroundParallel parallel)
        {
            m_Parallel = parallel;
            m_PassOne = (index, worker) =>
            {
                m_First[index] = index;
                Seen(worker);
            };
            m_PassTwo = (index, worker) => m_Second[index] = m_First[index] * 2;
        }

        private void Seen(int worker)
        {
            int seen;
            do
            {
                seen = MostWorker;
            }
            while (worker > seen && Interlocked.CompareExchange(ref MostWorker, worker, seen) != seen);
        }

        public bool Gather(NumberInput input) => true;

        public void Compute(NumberInput input, NumberOutput output)
        {
            m_Parallel.For(m_First.Length, 8, m_PassOne);
            m_Parallel.For(m_Second.Length, 8, m_PassTwo);
            var sum = 0;
            foreach (var value in m_Second)
                sum += value;
            output.Value = sum;
        }

        public void Apply(NumberOutput output)
        {
            Applies++;
            Applied = output.Value;
        }
    }

    internal static class Harness
    {
        public static BackgroundTestHarness Inline() => new BackgroundTestHarness();

        public static BackgroundTestHarness Pool(int workers = 4)
            => new BackgroundTestHarness(new BackgroundSettings { mode = BackgroundSettings.ModeBackground, workers = workers });
    }
}
