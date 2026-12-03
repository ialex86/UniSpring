using System;
using System.Threading;
using NUnit.Framework;
using UniSpring.Background.Internal;
using UniSpring.DependencyInjection;

namespace UniSpring.Background.Tests
{
    /// <summary>The mechanism inside a real container: found beans, injected objects, the [Async] advice.</summary>
    [TestFixture]
    public sealed class ContainerTests
    {
        private CaptureLog m_Log;

        [SetUp]
        public void SetUp() => m_Log = new CaptureLog();

        [TearDown]
        public void TearDown() => m_Log.Dispose();

        [Background]
        [Service]
        internal sealed class Lamps : IBackground<NumberInput, NumberOutput>
        {
            public int Applied;

            public bool Gather(NumberInput input)
            {
                input.Value = 21;
                return true;
            }

            public void Compute(NumberInput input, NumberOutput output) => output.Value = input.Value * 2;

            public void Apply(NumberOutput output) => Applied = output.Value;
        }

        internal sealed class Plan
        {
            public int Beams;
        }

        internal interface IPlanner
        {
            Pending<Plan> Make(int beams);
        }

        [Service]
        internal sealed class Planner : IPlanner
        {
            public int Thread;

            [Async]
            public Pending<Plan> Make(int beams)
            {
                Thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                return Pending.Of(new Plan { Beams = beams });
            }
        }

        /// <summary>Injects a computation while the container is still starting its beans.</summary>
        [Service]
        internal sealed class EarlyHost : ILifecycle
        {
            private readonly ApplicationContext m_Context;
            public readonly Doubler Made = new Doubler { Next = 4 };

            public EarlyHost(ApplicationContext context)
            {
                m_Context = context;
            }

            public void Start() => m_Context.Autowire(Made);

            public void Stop()
            {
            }
        }

        private static ApplicationContext Build(string mode, params Type[] more)
        {
            var types = new System.Collections.Generic.List<Type>
            {
                typeof(BackgroundShared), typeof(BackgroundRunner), typeof(AsyncInterceptor),
                typeof(Lamps), typeof(Planner)
            };
            types.AddRange(more);
            return ApplicationContext.Build(types, new ContextOptions
            {
                Configure = context => context.RegisterInstance(new BackgroundSettings { mode = mode, workers = 2 })
            });
        }

        private static void StepUntil(BackgroundRunner runner, Func<bool> done)
        {
            for (var tries = 0; tries < 5000 && !done(); tries++)
            {
                runner.Step();
                Thread.Sleep(1);
            }

            Assert.IsTrue(done(), "not done in time");
        }

        [Test]
        public void A_Bean_With_The_Attribute_Is_Found_And_Its_Rounds_Run()
        {
            var context = Build(BackgroundSettings.ModeInline);
            var runner = context.Get<BackgroundRunner>();

            runner.Step();

            Assert.AreEqual(42, context.Get<Lamps>().Applied);
            Assert.AreEqual(1, context.Get<IBackgroundStats>().Count);
            Assert.AreSame(runner, context.Get<IBackgroundRounds>());
            context.Dispose();
        }

        [Test]
        public void An_Injected_Object_That_Is_A_Computation_Joins()
        {
            var context = Build(BackgroundSettings.ModeInline);
            var runner = context.Get<BackgroundRunner>();
            var doubler = new Doubler { Next = 5 };

            context.Autowire(doubler);
            context.Autowire(doubler);
            context.Autowire(new object());
            runner.Step();

            Assert.AreEqual(10, doubler.Applied);
            Assert.AreEqual(2, context.Get<IBackgroundStats>().Count);
            Assert.Throws<InvalidOperationException>(() => context.Autowire(new Unmarked()));
            context.Dispose();
        }

        [Test]
        public void An_Object_Injected_While_The_Container_Starts_Joins_Once_It_Runs()
        {
            var context = Build(BackgroundSettings.ModeInline, typeof(EarlyHost));
            var runner = context.Get<BackgroundRunner>();

            runner.Step();

            Assert.AreEqual(8, context.Get<EarlyHost>().Made.Applied);
            context.Dispose();
        }

        [Test]
        public void An_Async_Method_Of_A_Bean_Runs_On_The_Pool()
        {
            var context = Build(BackgroundSettings.ModeBackground);
            var runner = context.Get<BackgroundRunner>();
            Plan made = null;

            context.Get<IPlanner>().Make(9).Then(plan => made = plan);
            StepUntil(runner, () => made != null);

            Assert.AreEqual(9, made.Beams);
            context.Dispose();
        }

        [Test]
        public void The_Container_Stops_The_Pool()
        {
            var context = Build(BackgroundSettings.ModeBackground);
            var runner = context.Get<BackgroundRunner>();
            var lamps = context.Get<Lamps>();
            StepUntil(runner, () => lamps.Applied == 42);
            var pool = runner.Scheduler.Pool;
            Assert.Greater(pool.Threads, 0);

            context.Dispose();

            Assert.AreEqual(0, pool.Threads);
        }
    }
}
