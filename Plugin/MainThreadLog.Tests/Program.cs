// Unit test for MainThreadLog. A log line raised on a background thread (the
// sidecar's output and exit handlers) must never reach the game's log from
// that thread: it waits in a bounded queue and is written, in order, by the
// main thread.
//
// Exit code 0 = pass, 1 = fail.

using System;
using System.Collections.Generic;
using System.Threading;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    if (cond) Console.WriteLine("  ok   " + msg);
    else { Console.Error.WriteLine("  FAIL " + msg); failures++; }
}

var written = new List<(LogLevel Level, string Text, int Thread)>();
MainThreadLog Make(int capacity = 4) => new MainThreadLog(
    (level, text) =>
    {
        lock (written) written.Add((level, text, Thread.CurrentThread.ManagedThreadId));
    },
    n => "dropped " + n,
    capacity);

void OffThread(Action a)
{
    var t = new Thread(() => a());
    t.Start();
    t.Join();
}

int me = Thread.CurrentThread.ManagedThreadId;

// --- 1. Before a main thread is bound, every line goes straight through. ---
{
    written.Clear();
    var log = Make();
    OffThread(() => log.Write(LogLevel.Info, "early"));
    Check(written.Count == 1 && written[0].Text == "early", "unbound: line written at once");
}

// --- 2. Off-thread lines wait; the main thread's drain writes them in order. ---
{
    written.Clear();
    var log = Make();
    log.BindMainThread();
    OffThread(() =>
    {
        log.Write(LogLevel.Info, "a");
        log.Write(LogLevel.Warning, "b");
    });
    Check(written.Count == 0, "bound: off-thread lines are not written by the thread that raised them");
    Check(log.Pending == 2, "bound: both lines wait");
    log.Drain();
    Check(written.Count == 2 && written[0].Text == "a" && written[1].Text == "b", "drain writes in order");
    Check(written[1].Level == LogLevel.Warning, "drain keeps each line's level");
    Check(written.TrueForAll(w => w.Thread == me), "drain writes on the main thread");
    Check(log.Pending == 0, "queue empty after drain");
}

// --- 3. A main-thread write drains older queued lines first. ---
{
    written.Clear();
    var log = Make();
    log.BindMainThread();
    OffThread(() => log.Write(LogLevel.Info, "old"));
    log.Write(LogLevel.Info, "new");
    Check(written.Count == 2 && written[0].Text == "old" && written[1].Text == "new", "main-thread write drains first so order holds");
}

// --- 4. Over capacity the oldest lines are dropped and counted. ---
{
    written.Clear();
    var log = Make(3);
    log.BindMainThread();
    OffThread(() =>
    {
        for (int i = 1; i <= 5; i++) log.Write(LogLevel.Info, "l" + i);
    });
    Check(log.Pending == 3, "queue holds at most its capacity");
    log.Drain();
    Check(written.Count == 4, "drain writes a drop note and the survivors");
    Check(written[0].Text == "dropped 2" && written[0].Level == LogLevel.Warning, "drop note comes first with the count");
    Check(written[1].Text == "l3" && written[3].Text == "l5", "newest lines survive");
    written.Clear();
    log.Drain();
    Check(written.Count == 0, "drop count resets after it is reported");
}

// --- 5. Drain off the main thread does nothing. ---
{
    written.Clear();
    var log = Make();
    log.BindMainThread();
    OffThread(() =>
    {
        log.Write(LogLevel.Info, "x");
        log.Drain();
    });
    Check(written.Count == 0 && log.Pending == 1, "off-thread drain leaves the queue alone");
}

// --- 6. A sink that logs again does not recurse into the drain. ---
{
    var seen = new List<string>();
    MainThreadLog log = null;
    log = new MainThreadLog(
        (level, text) =>
        {
            seen.Add(text);
            if (text == "first") log.Write(LogLevel.Info, "from-sink");
        },
        n => "dropped " + n,
        4);
    log.BindMainThread();
    OffThread(() => log.Write(LogLevel.Info, "first"));
    log.Drain();
    Check(seen.Count == 2 && seen[0] == "first" && seen[1] == "from-sink", "re-entrant write inside the sink is written once, in order");
}

// --- 7. Many writer threads: nothing is lost under capacity, nothing written off-thread. ---
{
    written.Clear();
    var log = Make(1000);
    log.BindMainThread();
    var threads = new List<Thread>();
    for (int t = 0; t < 8; t++)
    {
        int id = t;
        var th = new Thread(() =>
        {
            for (int i = 0; i < 50; i++) log.Write(LogLevel.Info, $"{id}:{i}");
        });
        threads.Add(th);
        th.Start();
    }
    threads.ForEach(t => t.Join());
    Check(written.Count == 0, "concurrent writers write nothing themselves");
    log.Drain();
    Check(written.Count == 400 && written.TrueForAll(w => w.Thread == me), "all 400 lines drained on the main thread");
}

// --- 8. Invalid capacity is refused. ---
{
    bool threw = false;
    try { Make(0); } catch (ArgumentOutOfRangeException) { threw = true; }
    Check(threw, "capacity below one is refused");
}

if (failures > 0)
{
    Console.Error.WriteLine($"{failures} FAILED");
    return 1;
}
Console.WriteLine("ALL PASS");
return 0;
