using System;
using UniSpring.Data;

namespace UniSpring.Background
{
    /// <summary>
    /// The settings of the background computations: one object for the pool and the scheduler. Read from
    /// <c>Resources/UniSpring/Background</c> when the file is there (the defaults otherwise); changed while the
    /// game runs through <see cref="IBackgroundSettings"/>.
    /// </summary>
    [Serializable]
    [ConfigurationProperties(Path)]
    public sealed class BackgroundSettings
    {
        public const string Path = "UniSpring/Background";

        public const string ModeBackground = "background";
        public const string ModeInline = "inline";

        /// <summary>Threads of the pool; 0: the cores minus two, one at least.</summary>
        public int workers;

        /// <summary>The threads' priority: a name of <c>System.Threading.ThreadPriority</c>.</summary>
        public string threadPriority = "BelowNormal";

        /// <summary><c>background</c>, or <c>inline</c>: everything on the main thread, at once.</summary>
        public string mode = ModeBackground;

        /// <summary>Worker threads of Unity's job system; -1: left as they are.</summary>
        public int jobWorkers = -1;

        /// <summary>The low queue is served first when it has waited this many hand-outs of work, so it never starves.</summary>
        public int lowEvery = 8;

        /// <summary>The normal queue is served first when it has waited this many hand-outs, so high work never starves it.</summary>
        public int normalEvery = 4;

        /// <summary>
        /// Milliseconds a frame for the scheduler's work on the main thread: Gather, Apply (and Compute in inline
        /// mode) and the callbacks of [Async] results. 0: no limit. What is put off runs first in the next frame;
        /// high-priority computations are never put off.
        /// </summary>
        public float frameBudgetMs;

        /// <summary>Old name of <see cref="frameBudgetMs"/> (0.5.0), read when that is 0.</summary>
        public float applyBudgetMs;

        /// <summary>A failing computation is reported at most once in this many seconds.</summary>
        public float failureReportSeconds = 10f;

        /// <summary>A round in flight longer than this is warned about once; 0: never.</summary>
        public float stallWarnSeconds = 2f;

        /// <summary>How long the rounds in flight are waited for when the container stops.</summary>
        public float shutdownTimeoutSeconds = 5f;

        public BackgroundOverride[] overrides = new BackgroundOverride[0];

        public bool Inline => string.Equals(mode, ModeInline, StringComparison.OrdinalIgnoreCase);

        /// <summary>A copy: the settings in force are never the caller's object.</summary>
        public BackgroundSettings Clone()
        {
            var copy = (BackgroundSettings)MemberwiseClone();
            var source = overrides ?? new BackgroundOverride[0];
            copy.overrides = new BackgroundOverride[source.Length];
            for (var index = 0; index < source.Length; index++)
                copy.overrides[index] = source[index] != null ? source[index].Clone() : null;
            return copy;
        }
    }

    /// <summary>One computation's settings, by its name.</summary>
    [Serializable]
    public sealed class BackgroundOverride
    {
        public string name;

        /// <summary>Seconds between rounds; below zero: the computation's own.</summary>
        public float every = -1f;

        /// <summary><c>High</c>, <c>Normal</c>, <c>Low</c>; empty: the computation's own.</summary>
        public string priority = "";

        /// <summary>False: no round starts until it is true again.</summary>
        public bool enabled = true;

        public BackgroundOverride Clone() => (BackgroundOverride)MemberwiseClone();
    }
}
