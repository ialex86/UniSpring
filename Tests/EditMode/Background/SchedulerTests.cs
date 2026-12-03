using System;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using UniSpring.Background.Internal;
using UniSpring.Background.Testing;

namespace UniSpring.Background.Tests
{
    /// <summary>The scheduler's rounds: when a computation is gathered, sent, applied, dropped and reported.</summary>
    [TestFixture]
    public sealed class SchedulerTests
    {
        private CaptureLog m_Log;

        [SetUp]
        public void SetUp() => m_Log = new CaptureLog();

        [TearDown]
        public void TearDown() => m_Log.Dispose();

        [Test]
        public void Inline_A_Round_Is_Gathered_Computed_And_Applied_In_One_Pump()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler { Next = 21 };
                harness.Add(doubler);

                harness.Pump();

                Assert.AreEqual(1, doubler.Gathers);
                Assert.AreEqual(1, doubler.Computes);
                Assert.AreEqual(1, doubler.Applies);
                Assert.AreEqual(42, doubler.Applied);
            }
        }

        [Test]
        public void On_The_Pool_The_Work_Runs_On_Another_Thread_And_Is_Applied_In_A_Later_Pump()
        {
            using (var harness = Harness.Pool())
            {
                var doubler = new Doubler { Next = 4 };
                harness.Add(doubler);

                harness.Pump();
                Assert.AreEqual(0, doubler.Applies, "the main thread never waits for the round it just sent");
                Assert.IsTrue(harness.PumpUntil(() => doubler.Applies > 0));

                Assert.AreEqual(8, doubler.Applied);
                Assert.AreNotEqual(Thread.CurrentThread.ManagedThreadId, doubler.ComputeThread);
            }
        }

        [Test]
        public void A_New_Round_Starts_Only_After_The_Last_One_Is_Applied()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler();
                harness.Add(doubler);
                harness.Hold = true;

                harness.Pump(5);
                Assert.AreEqual(1, doubler.Gathers);
                Assert.AreEqual(0, doubler.Applies);

                harness.Hold = false;
                harness.Delay = 1;
                harness.Pump();
                Assert.AreEqual(1, doubler.Applies);
                Assert.AreEqual(2, doubler.Gathers, "the next round is gathered in the pump that applied the last");
            }
        }

        [Test]
        public void A_Delayed_Round_Is_Applied_That_Many_Pumps_Later()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler();
                harness.Add(doubler);
                harness.Delay = 2;

                harness.Pump();
                harness.Pump();
                Assert.AreEqual(0, doubler.Applies);
                harness.Pump();
                Assert.AreEqual(1, doubler.Applies);
            }
        }

        [Test]
        public void Rounds_Start_No_Sooner_Than_The_Pace_Apart()
        {
            using (var harness = Harness.Inline())
            {
                var slow = new SlowDoubler();
                harness.Add(slow);

                harness.Pump(3, 0.25);
                Assert.AreEqual(1, slow.Applies);
                harness.Pump(1, 0.5);
                Assert.AreEqual(2, slow.Applies);
            }
        }

        [Test]
        public void The_Pace_Interface_Is_Read_Before_Every_Round()
        {
            using (var harness = Harness.Inline())
            {
                var paced = new PacedDoubler { Pace = 5f };
                harness.Add(paced);
                harness.Pump();
                harness.Pump(1, 1.0);
                Assert.AreEqual(1, paced.Applies);

                harness.Now += 5.0;
                paced.Pace = 0.5f;
                harness.Pump();
                harness.Pump(1, 0.6);
                Assert.AreEqual(3, paced.Applies);
            }
        }

        [Test]
        public void A_Shorter_Pace_Takes_Effect_At_Once()
        {
            using (var harness = Harness.Inline())
            {
                var paced = new PacedDoubler { Pace = 60f };
                harness.Add(paced);
                harness.Pump();

                paced.Pace = 0.5f;
                harness.Pump(1, 1.0);

                Assert.AreEqual(2, paced.Applies, "not held back by the pace the last round started with");
            }
        }

        [Test]
        public void A_Computation_Is_Told_When_It_Is_Released()
        {
            using (var harness = Harness.Inline())
            {
                var destroyed = new OwningDoubler();
                var removed = new OwningDoubler();
                var kept = new OwningDoubler();
                harness.Add(destroyed);
                var registration = harness.Add(removed);
                harness.Add(kept);
                harness.Pump();

                harness.Destroy(destroyed);
                Assert.AreEqual(0, destroyed.Released, "not before the scheduler's next step");
                harness.Pump();
                registration.Dispose();

                Assert.AreEqual(1, destroyed.Released);
                Assert.IsTrue(destroyed.OutputWasDisposedFirst);
                Assert.AreEqual(1, removed.Released);
                Assert.AreEqual(0, kept.Released);
                harness.Dispose();
                Assert.AreEqual(1, kept.Released, "the container stopping releases the rest");
            }
        }

        [Test]
        public void Removed_In_Flight_It_Is_Released_Only_After_Its_Work_Ended()
        {
            using (var harness = Harness.Pool())
            {
                var owning = new OwningDoubler { Gate = new ManualResetEventSlim(false) };
                var registration = harness.Add(owning);
                harness.Pump();
                var computing = 0;
                var releaser = new Thread(() =>
                {
                    Thread.Sleep(30);
                    computing = owning.Released;
                    owning.Gate.Set();
                });
                releaser.Start();

                registration.Dispose();
                releaser.Join();
                Assert.IsTrue(harness.PumpUntil(() => owning.Released == 1));

                Assert.AreEqual(0, computing, "not released while its Compute still ran");
                Assert.AreEqual(1, owning.Released);
                Assert.AreEqual(0, owning.Applies);
            }
        }

        [Test]
        public void An_Empty_Gather_Starts_No_Round_And_Is_Asked_Again()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler { Skip = true };
                harness.Add(doubler);

                harness.Pump(3);
                Assert.AreEqual(3, doubler.Gathers);
                Assert.AreEqual(0, doubler.Computes);

                doubler.Skip = false;
                harness.Pump();
                Assert.AreEqual(1, doubler.Applies);
            }
        }

        [Test]
        public void Request_Starts_A_Round_Without_Waiting_For_The_Pace()
        {
            using (var harness = Harness.Inline())
            {
                var slow = new SlowDoubler();
                harness.Add(slow);
                harness.Pump();
                harness.Pump();
                Assert.AreEqual(1, slow.Applies);

                harness.Rounds.Request(slow);
                harness.Pump();
                Assert.AreEqual(2, slow.Applies);
            }
        }

        [Test]
        public void A_Discarded_Round_Is_Not_Applied_And_The_Next_One_Is()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler();
                harness.Add(doubler);
                harness.Delay = 1;
                harness.Pump();

                harness.Rounds.Discard(doubler);
                Assert.IsTrue(harness.Rounds.IsCancelled(doubler));
                harness.Pump();
                Assert.AreEqual(0, doubler.Applies);
                Assert.IsFalse(harness.Rounds.IsCancelled(doubler), "the next round is not cancelled");

                harness.Pump();
                Assert.AreEqual(1, doubler.Applies);
            }
        }

        [Test]
        public void SinceApplied_Grows_While_The_Workers_Are_Late()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler();
                harness.Add(doubler);
                harness.Pump();
                harness.Hold = true;

                harness.Pump(4, 0.5);

                Assert.AreEqual(2.0, harness.Rounds.SinceApplied(doubler), 1e-6);
            }
        }

        [Test]
        public void Removed_In_Flight_It_Is_Not_Applied_And_Its_Buffers_Are_Released()
        {
            using (var harness = Harness.Pool())
            {
                var doubler = new KeepingDoubler { Gate = new ManualResetEventSlim(false) };
                var registration = harness.Add(doubler);
                harness.Pump();
                var releaser = new Thread(() =>
                {
                    Thread.Sleep(30);
                    doubler.Gate.Set();
                });
                releaser.Start();

                registration.Dispose();
                releaser.Join();
                harness.Pump(3);

                Assert.AreEqual(0, doubler.Applies);
                Assert.AreEqual(0, harness.Stats.Count);
            }
        }

        [Test]
        public void Removing_A_Computation_Never_Waits_On_The_Main_Thread()
        {
            using (var harness = Harness.Pool())
            {
                var owning = new OwningDoubler { Gate = new ManualResetEventSlim(false) };
                var registration = harness.Add(owning);
                harness.Pump();
                Assert.IsTrue(harness.PumpUntil(() => owning.Computes == 1));

                var watch = System.Diagnostics.Stopwatch.StartNew();
                registration.Dispose();
                harness.Pump(3);
                Assert.Less(watch.ElapsedMilliseconds, 1000, "not the 5 s shutdown timeout");
                Assert.AreEqual(0, owning.Released, "its Compute still runs");

                owning.Gate.Set();
                Assert.IsTrue(harness.PumpUntil(() => owning.Released == 1));
                Assert.AreEqual(0, owning.Applies);
            }
        }

        [Test]
        public void Buffers_That_Are_Disposable_Are_Disposed_With_The_Computation()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler();
                var registration = harness.Add(doubler);
                harness.Pump();
                var output = doubler.LastOutput;

                registration.Dispose();

                Assert.IsTrue(output.Disposed);
            }
        }

        [Test]
        public void Adding_And_Removing_From_An_Apply_Is_Safe()
        {
            using (var harness = Harness.Inline())
            {
                var first = new Doubler();
                var second = new Doubler();
                IDisposable registration = null;
                registration = harness.Add(first);
                first.OnApply = () =>
                {
                    first.OnApply = null;
                    registration.Dispose();
                    harness.Add(second);
                };

                harness.Pump(3);

                Assert.AreEqual(1, first.Applies);
                Assert.AreEqual(2, second.Applies);
            }
        }

        [Test]
        public void A_Destroyed_Object_Leaves_And_A_Disabled_One_Rests()
        {
            using (var harness = Harness.Inline())
            {
                var gone = new Doubler();
                var resting = new Doubler();
                harness.Add(gone);
                harness.Add(resting);
                harness.Pump();

                harness.Destroy(gone);
                harness.SetActive(resting, false);
                harness.Pump(3);
                Assert.AreEqual(1, gone.Gathers);
                Assert.AreEqual(1, resting.Gathers);
                Assert.AreEqual(1, harness.Stats.Count);

                harness.SetActive(resting, true);
                harness.Pump();
                Assert.AreEqual(2, resting.Applies);
            }
        }

        [Test]
        public void A_Failing_Compute_Drops_The_Round_And_The_Computation_Goes_On()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler { ThrowInCompute = true };
                harness.Add(doubler);

                harness.Pump();
                Assert.AreEqual(0, doubler.Applies);
                Assert.AreEqual(1, m_Log.Count("ERROR"));

                doubler.ThrowInCompute = false;
                harness.Pump();
                Assert.AreEqual(1, doubler.Applies);
            }
        }

        [Test]
        public void A_Failing_Gather_And_A_Failing_Apply_Are_Caught_Too()
        {
            using (var harness = Harness.Inline())
            {
                var gather = new Doubler { ThrowInGather = true };
                var apply = new Doubler { ThrowInApply = true };
                var fine = new Doubler();
                harness.Add(gather);
                harness.Add(apply);
                harness.Add(fine);

                harness.Pump(2);

                Assert.AreEqual(2, fine.Applies, "one failing computation does not stop the others");
                Assert.AreEqual(2, gather.Gathers);
                Assert.AreEqual(2, apply.Applies);
                BackgroundStat stat;
                Assert.IsTrue(harness.Stats.TryGet("Doubler", out stat));
            }
        }

        [Test]
        public void Failures_Are_Reported_Once_In_The_Report_Period_With_The_Skipped_Count()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler { ThrowInCompute = true };
                harness.Add(doubler);

                harness.Pump(5, 1.0);
                Assert.AreEqual(1, m_Log.Count("ERROR"));

                harness.Pump(1, 10.0);
                Assert.AreEqual(2, m_Log.Count("ERROR"));
                StringAssert.Contains("4 more failures", m_Log.Last("ERROR"));
            }
        }

        [Test]
        public void With_Stop_A_Failing_Computation_Is_Removed_And_Told()
        {
            using (var harness = Harness.Inline())
            {
                var stopping = new StoppingDoubler { ThrowInCompute = true };
                harness.Add(stopping);

                harness.Pump(3);

                Assert.AreEqual(1, stopping.Gathers);
                Assert.IsNotNull(stopping.StoppedWith);
                Assert.AreEqual(0, harness.Stats.Count);
            }
        }

        [Test]
        public void KeepOutput_Leaves_The_Applied_Output_Alone_Until_The_Next_Apply()
        {
            using (var harness = Harness.Inline())
            {
                var keeping = new KeepingDoubler { Next = 1 };
                harness.Add(keeping);
                harness.Pump();
                var first = keeping.LastOutput;
                Assert.AreEqual(2, first.Value);

                keeping.Next = 5;
                harness.Hold = true;
                harness.Pump();
                Assert.AreEqual(2, first.Value, "the round in flight writes the other buffer");

                harness.Hold = false;
                harness.Delay = 1;
                harness.Pump();
                Assert.AreNotSame(first, keeping.LastOutput);
                Assert.AreEqual(10, keeping.LastOutput.Value);
            }
        }

        [Test]
        public void Without_KeepOutput_One_Output_Is_Reused()
        {
            using (var harness = Harness.Inline())
            {
                var doubler = new Doubler();
                harness.Add(doubler);
                harness.Pump(2);

                Assert.AreSame(doubler.Outputs[0], doubler.Outputs[1]);
            }
        }

        [Test]
        public void Over_Elements_Every_Index_Is_Computed_Once_With_A_Worker_Per_Thread()
        {
            using (var harness = Harness.Pool())
            {
                var squares = new Squares { Elements = 1000, MostRounds = 1 };
                harness.Add(squares);

                Assert.IsTrue(harness.PumpUntil(() => squares.Applies > 0));

                Assert.AreEqual(1000, squares.Report.Count);
                Assert.AreEqual(0, squares.Report.FailedCount);
                for (var index = 0; index < 1000; index++)
                {
                    Assert.AreEqual(1, squares.Slots[index], "index " + index);
                    Assert.AreEqual(index * index, squares.Values[index]);
                }

                var used = 0;
                foreach (var scratch in squares.Made)
                    used += scratch.Used;
                Assert.AreEqual(1000, used);
                Assert.AreEqual(harness.Parallel.Slots, squares.Workers, "a worker context per slot, made once");
            }
        }

        [Test]
        public void Over_Elements_A_Failing_Element_Is_In_The_Report_And_The_Round_Is_Applied()
        {
            using (var harness = Harness.Inline())
            {
                var squares = new Squares { Elements = 10, FailAt = 3 };
                harness.Add(squares);

                harness.Pump();

                Assert.AreEqual(1, squares.Applies);
                Assert.AreEqual(1, squares.Report.FailedCount);
                Assert.IsTrue(squares.Report.Failed(3));
                Assert.IsFalse(squares.Report.Failed(4));
                Assert.AreEqual(16, squares.Values[4]);
                Assert.AreEqual(1, m_Log.Count("ERROR"));
            }
        }

        [Test]
        public void Over_Elements_An_Empty_Round_Is_Applied_At_Once()
        {
            using (var harness = Harness.Pool())
            {
                var squares = new Squares { Elements = 0 };
                harness.Add(squares);

                Assert.IsTrue(harness.PumpUntil(() => squares.Applies > 0));
                Assert.AreEqual(0, squares.Report.Count);
            }
        }

        [Test]
        public void The_Parallel_Loop_Splits_A_Compute_Over_The_Pool()
        {
            using (var harness = Harness.Pool())
            {
                var twoPass = new TwoPass(harness.Parallel);
                harness.Add(twoPass);

                Assert.IsTrue(harness.PumpUntil(() => twoPass.Applies > 2));

                Assert.AreEqual(199 * 200, twoPass.Applied);
                Assert.Less(twoPass.MostWorker, harness.Parallel.Slots);
            }
        }

        [Test]
        public void The_Parallel_Loop_Runs_Here_In_Inline_Mode_And_Is_Refused_On_The_Main_Thread_Otherwise()
        {
            using (var harness = Harness.Inline())
            {
                var twoPass = new TwoPass(harness.Parallel);
                harness.Add(twoPass);
                harness.Pump();
                Assert.AreEqual(199 * 200, twoPass.Applied);
            }

            using (var harness = Harness.Pool())
                Assert.Throws<InvalidOperationException>(() => harness.Parallel.For(10, 2, (index, worker) => { }));
        }

        [Test]
        public void The_Parallel_Loop_Rethrows_The_First_Failure()
        {
            using (var harness = Harness.Inline())
            {
                Assert.Throws<InvalidOperationException>(() => harness.Parallel.For(10, 2, (index, worker) =>
                {
                    if (index == 5)
                        throw new InvalidOperationException("five");
                }));
            }
        }

        [Test]
        public void The_Apply_Budget_Puts_Later_Applies_Off_But_Never_A_High_One()
        {
            var settings = new BackgroundSettings { mode = BackgroundSettings.ModeInline, applyBudgetMs = 1f };
            using (var harness = new BackgroundTestHarness(settings))
            {
                var first = new Doubler { ApplySleepMs = 5 };
                var second = new NamedDoubler();
                var urgent = new UrgentDoubler();
                harness.Add(first);
                harness.Add(second);
                harness.Add(urgent);
                harness.Delay = 1;
                harness.Pump();

                harness.Pump();
                Assert.AreEqual(1, first.Applies);
                Assert.AreEqual(0, second.Applies, "the budget was spent by the first");
                Assert.AreEqual(1, urgent.Applies, "a high-priority computation is applied anyway");

                first.ApplySleepMs = 0;
                harness.Pump();
                Assert.AreEqual(1, second.Applies);
                BackgroundStat stat;
                Assert.IsTrue(harness.Stats.TryGet("Lamps", out stat));
                Assert.AreEqual(1, stat.Deferred);
            }
        }

        [Test]
        public void The_Frame_Budget_Counts_Gathers_And_Lets_Every_Computation_Have_Its_Turn()
        {
            var settings = new BackgroundSettings { mode = BackgroundSettings.ModeInline, frameBudgetMs = 1f };
            using (var harness = new BackgroundTestHarness(settings))
            {
                var first = new Doubler { ApplySleepMs = 3 };
                var second = new Doubler { ApplySleepMs = 3 };
                var third = new Doubler { ApplySleepMs = 3 };
                harness.Add(first);
                harness.Add(second);
                harness.Add(third);

                harness.Pump(3);

                Assert.AreEqual(1, first.Applies);
                Assert.AreEqual(1, second.Applies, "the step starts where the last one stopped");
                Assert.AreEqual(1, third.Applies, "the last computation is not starved by the first");
                Assert.AreEqual(1, third.Gathers, "a gather is put off too, once the frame is spent");
            }
        }

        [Test]
        public void Settings_Change_The_Pool_While_It_Runs()
        {
            using (var harness = Harness.Pool(1))
            {
                var doubler = new Doubler();
                harness.Add(doubler);
                Assert.IsTrue(harness.PumpUntil(() => doubler.Applies > 0));
                Assert.AreEqual(1, harness.Stats.Pool.Workers);

                var settings = harness.Settings.Current;
                settings.workers = 2;
                settings.jobWorkers = 5;
                harness.Settings.Apply(settings);
                var before = doubler.Applies;
                Assert.IsTrue(harness.PumpUntil(() => doubler.Applies > before + 5));

                // Never more threads than the machine has cores (the slots).
                Assert.AreEqual(Math.Min(2, harness.Parallel.Slots), harness.Stats.Pool.Workers);
                Assert.AreEqual(5, harness.JobWorkers);
                Assert.AreEqual(2, harness.Settings.Current.workers);
            }
        }

        [Test]
        public void Switching_To_Inline_Keeps_The_Round_In_Flight()
        {
            using (var harness = Harness.Pool())
            {
                var doubler = new Doubler { Next = 3 };
                harness.Add(doubler);
                harness.Pump();

                var settings = harness.Settings.Current;
                settings.mode = BackgroundSettings.ModeInline;
                harness.Settings.Apply(settings);
                harness.Pump();

                Assert.AreEqual(6, doubler.Applied);
                Assert.IsTrue(harness.Stats.Pool.Inline);
                Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, doubler.ComputeThread, "the next round ran here");
            }
        }

        [Test]
        public void An_Override_Turns_A_Computation_Off_And_Sets_Its_Pace()
        {
            using (var harness = Harness.Inline())
            {
                var lamps = new NamedDoubler();
                harness.Add(lamps);
                harness.Pump();

                var settings = harness.Settings.Current;
                settings.overrides = new[] { new BackgroundOverride { name = "Lamps", enabled = false } };
                harness.Settings.Apply(settings);
                harness.Pump(3);
                Assert.AreEqual(1, lamps.Applies);

                settings.overrides = new[] { new BackgroundOverride { name = "Lamps", every = 2f } };
                harness.Settings.Apply(settings);
                harness.Pump(3, 0.5);
                Assert.AreEqual(1, lamps.Applies, "the pace counts from the start of the last round");
                harness.Pump(1, 0.5);
                Assert.AreEqual(2, lamps.Applies);
            }
        }

        [Test]
        public void Inline_And_The_Pool_Give_The_Same_Result()
        {
            int[] inline;
            using (var harness = Harness.Inline())
            {
                var squares = new Squares { Elements = 300 };
                harness.Add(squares);
                harness.Pump();
                inline = (int[])squares.Values.Clone();
            }

            using (var harness = Harness.Pool())
            {
                var squares = new Squares { Elements = 300 };
                harness.Add(squares);
                Assert.IsTrue(harness.PumpUntil(() => squares.Applies > 0));
                Assert.AreEqual(inline, squares.Values);
            }
        }

        [Test]
        public void A_Round_That_Does_Not_End_Is_Warned_About_Once()
        {
            using (var harness = Harness.Pool())
            {
                var doubler = new Doubler { Gate = new ManualResetEventSlim(false) };
                harness.Add(doubler);
                harness.Pump();

                harness.Pump(3, 1.5);
                Assert.AreEqual(1, m_Log.Count("WARN"));
                doubler.Gate.Set();
            }
        }

        [Test]
        public void Stopping_Cancels_The_Rounds_And_Ends_The_Threads()
        {
            var harness = Harness.Pool();
            var doubler = new Doubler();
            harness.Add(doubler);
            Assert.IsTrue(harness.PumpUntil(() => doubler.Applies > 0));
            Assert.Greater(harness.Stats.Pool.Threads, 0);
            var output = doubler.LastOutput;

            harness.Dispose();

            Assert.AreEqual(0, harness.Stats.Pool.Threads);
            Assert.IsTrue(output.Disposed);
            Assert.Throws<InvalidOperationException>(() => harness.Add(new Doubler()));
        }

        [Test]
        public void A_Class_Without_The_Attribute_Or_With_Two_Forms_Is_Refused_By_Name()
        {
            using (var harness = Harness.Inline())
            {
                var failure = Assert.Throws<InvalidOperationException>(() => harness.Add(new Unmarked()));
                StringAssert.Contains("Unmarked", failure.Message);
                Assert.Throws<InvalidOperationException>(() => harness.Add(new object()));
                var doubler = new Doubler();
                harness.Add(doubler);
                Assert.Throws<InvalidOperationException>(() => harness.Add(doubler));
            }
        }

        [Test]
        public void Statistics_Count_Rounds_And_Name_The_Computation()
        {
            using (var harness = Harness.Inline())
            {
                harness.Add(new NamedDoubler());
                harness.Pump(4);

                var stat = harness.Stats.Get(0);
                Assert.AreEqual("Lamps", stat.Name);
                Assert.AreEqual(4, stat.Rounds);
                Assert.AreEqual(0, stat.Failures);
                Assert.IsTrue(stat.Enabled);
            }
        }

        [Test]
        public void A_Round_Allocates_Nothing_Once_It_Is_Warm()
        {
            var allocated = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Public | BindingFlags.Static);
            if (allocated == null)
                Assert.Ignore("This runtime cannot count a thread's allocations.");
            using (var harness = Harness.Inline())
            {
                harness.Add(new Doubler { Record = false });
                harness.Add(new Squares { Elements = 64, Copy = false });
                harness.Pump(50);

                // What the measuring itself allocates is the same in both kinds of run: only the rounds differ.
                // The least of several runs: the runtime's own bookkeeping lands in one now and then.
                var few = long.MaxValue;
                var many = long.MaxValue;
                for (var run = 0; run < 3; run++)
                {
                    few = Math.Min(few, Allocated(allocated, harness, 10));
                    many = Math.Min(many, Allocated(allocated, harness, 1010));
                }

                Assert.LessOrEqual(many - few, 64, "bytes allocated by 1000 warm rounds of two computations");
            }
        }

        private static long Allocated(MethodInfo allocated, BackgroundTestHarness harness, int pumps)
        {
            var before = (long)allocated.Invoke(null, null);
            harness.Pump(pumps);
            return (long)allocated.Invoke(null, null) - before;
        }
    }
}
