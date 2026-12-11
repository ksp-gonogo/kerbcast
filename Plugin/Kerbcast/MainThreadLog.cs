using System;
using System.Collections.Generic;
using System.Threading;

namespace Kerbcast
{
    internal enum LogLevel
    {
        Info,
        Warning,
        Error,
    }

    /// <summary>
    /// Hands log lines to a sink on the main thread only. A line written on the
    /// main thread reaches the sink at once, after anything still queued; a line
    /// written on any other thread is queued until <see cref="Drain"/> runs on
    /// the main thread. The queue holds at most <see cref="Capacity"/> lines and
    /// drops the oldest beyond that, reporting how many went in one line of its
    /// own ahead of the rest. Used by the sidecar host, whose process output and
    /// exit handlers run on thread-pool threads.
    /// </summary>
    internal sealed class MainThreadLog
    {
        private readonly Action<LogLevel, string> _sink;
        private readonly Func<int, string> _droppedText;
        private readonly Queue<KeyValuePair<LogLevel, string>> _pending = new Queue<KeyValuePair<LogLevel, string>>();
        private readonly object _gate = new object();
        private int _mainThreadId;
        private int _dropped;
        private bool _draining;

        /* Once the game's debug screen has been opened, its console builds a
           UI text line for every log message on the thread that logged it, and
           creating a Unity object off the main thread crashes the game. Until
           a main thread is bound every line goes straight to the sink, as
           nothing can have started a thread yet. */
        public MainThreadLog(Action<LogLevel, string> sink, Func<int, string> droppedText, int capacity)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _droppedText = droppedText ?? throw new ArgumentNullException(nameof(droppedText));
            Capacity = capacity;
        }

        public int Capacity { get; }

        public int Pending
        {
            get
            {
                lock (_gate) return _pending.Count;
            }
        }

        public void BindMainThread() => Volatile.Write(ref _mainThreadId, Thread.CurrentThread.ManagedThreadId);

        public void Unbind() => Volatile.Write(ref _mainThreadId, 0);

        public bool OnMainThread
        {
            get
            {
                int main = Volatile.Read(ref _mainThreadId);
                return main == 0 || main == Thread.CurrentThread.ManagedThreadId;
            }
        }

        /// <summary>Writes the line now on the main thread, or queues it for the next drain on any other.</summary>
        public void Write(LogLevel level, string text)
        {
            if (OnMainThread)
            {
                Drain();
                _sink(level, text);
                return;
            }

            lock (_gate)
            {
                if (_pending.Count >= Capacity)
                {
                    _pending.Dequeue();
                    _dropped++;
                }
                _pending.Enqueue(new KeyValuePair<LogLevel, string>(level, text));
            }
        }

        /// <summary>
        /// Writes every queued line to the sink in the order it was written.
        /// Does nothing off the main thread, and nothing when called again from
        /// inside the sink.
        /// </summary>
        public void Drain()
        {
            if (!OnMainThread || _draining) return;

            KeyValuePair<LogLevel, string>[] lines;
            int dropped;
            lock (_gate)
            {
                if (_pending.Count == 0 && _dropped == 0) return;
                lines = _pending.ToArray();
                _pending.Clear();
                dropped = _dropped;
                _dropped = 0;
            }

            _draining = true;
            try
            {
                if (dropped > 0) _sink(LogLevel.Warning, _droppedText(dropped));
                foreach (var line in lines) _sink(line.Key, line.Value);
            }
            finally
            {
                _draining = false;
            }
        }
    }
}
