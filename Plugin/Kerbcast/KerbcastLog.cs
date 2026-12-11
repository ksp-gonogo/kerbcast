using UnityEngine;

namespace Kerbcast
{
    /// <summary>
    /// The log for code that can run off the main thread: queues the line and
    /// writes it to the game's log from the sidecar host's Update. Message text
    /// is unchanged from a direct Debug.Log call.
    /// </summary>
    internal static class KerbcastLog
    {
        private const int Capacity = 512;

        private static readonly MainThreadLog Log = new MainThreadLog(
            (level, text) =>
            {
                switch (level)
                {
                    case LogLevel.Error: Debug.LogError(text); break;
                    case LogLevel.Warning: Debug.LogWarning(text); break;
                    default: Debug.Log(text); break;
                }
            },
            dropped => $"[Kerbcast] {dropped} log lines from background threads were dropped",
            Capacity);

        public static void BindMainThread() => Log.BindMainThread();

        public static void Drain() => Log.Drain();

        public static void Info(string text) => Log.Write(LogLevel.Info, text);
    }
}
