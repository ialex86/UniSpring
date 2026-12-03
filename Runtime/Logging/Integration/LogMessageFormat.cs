using System;
using UniSpring.Logging.Domain;

namespace UniSpring.Logging.Integration
{
    /// <summary>
    /// One formatting rule for the Unity sink and the startup fallback:
    /// <c>[LEVEL][ShortName] message</c>. The caller owns the message body.
    /// </summary>
    internal static class LogMessageFormat
    {
        public static string Line(GameLogLevel level, string source, object message, Exception exception)
        {
            var prefix = "[" + level.ToString().ToUpperInvariant() + "][" + GameLogSource.ShortName(source) + "]";
            return prefix + " " + Body(source, message, exception);
        }

        private static string Body(string source, object rawMessage, Exception exception)
        {
            if (rawMessage == null && exception != null)
                return exception.GetType().Name + ": " + exception.Message;
            if (rawMessage == null)
                return "<null>";
            return rawMessage.ToString();
        }
    }

    /// <summary>
    /// Carries the GameLog line as the message of an exception entry, so the
    /// console shows source, text and the original stack trace as ONE entry.
    /// </summary>
    public sealed class GameLogException : Exception
    {
        public GameLogException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }
}
