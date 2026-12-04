using System;
using System.Threading;

namespace UniSpring.DependencyInjection
{
    // Diagnostic ancestry of an awaited operation, not ownership of the caller's ExecutionContext.
    // A stale inherited frame stops counting as soon as the operation releases its resource.
    internal static class CoordinationFlow
    {
        private static readonly AsyncLocal<Frame> s_Current = new AsyncLocal<Frame>();

        private sealed class Frame : IDisposable
        {
            internal readonly Frame Parent;
            internal readonly object Owner, Key;
            internal volatile bool Released;
            internal Frame(object owner, object key, Frame parent)
            { Owner = owner; Key = key; Parent = parent; }
            public void Dispose()
            {
                Released = true;
                s_Current.Value = Parent;
            }
        }

        internal static bool Contains(object owner, Predicate<object> sameKey)
        {
            for (var frame = s_Current.Value; frame != null; frame = frame.Parent)
                if (!frame.Released && ReferenceEquals(owner, frame.Owner) && sameKey(frame.Key)) return true;
            return false;
        }

        internal static IDisposable Enter(object owner, object key)
        {
            var frame = new Frame(owner, key, s_Current.Value);
            s_Current.Value = frame;
            return frame;
        }

        internal static Func<T> Capture<T>(Func<T> action)
        {
            var captured = s_Current.Value;
            if (captured == null) return action;
            return () =>
            {
                var previous = s_Current.Value;
                s_Current.Value = captured;
                try { return action(); }
                finally { s_Current.Value = previous; }
            };
        }
    }
}
