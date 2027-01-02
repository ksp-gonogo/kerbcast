using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * What each camera was told and when, by wire id, so a camera showing an
     * earlier instant can follow the order that stood then. An order equal
     * to the standing one adds nothing, a second at the same game time
     * replaces the first, and an order that only says "the default" adds
     * nothing where nothing was ever ordered. Before its first order a camera
     * reads the first. Unity-free; main thread only.
     */
    internal sealed class OrderLogs<T> where T : class
    {
        /* Entries kept per camera. Past it the oldest quarter goes, and what stood before the oldest left is not known (CutBefore). */
        public const int MaxEntries = 16384;

        private struct Entry
        {
            public double Ut;
            public T Order;
        }

        private sealed class Log
        {
            public readonly List<Entry> Entries = new List<Entry>();
            /* Given while the game's clock could not be read, stamped by the next Settle; null for none. */
            public T Waiting;
            /* The one waiting counts only if no order stands once the clock can be read. */
            public bool WaitingYields;
            /* When the oldest order left by the cap was given; no order is missing from then on. */
            public double CutUt = double.NegativeInfinity;
        }

        private readonly Dictionary<uint, Log> _logs = new Dictionary<uint, Log>();
        private readonly Func<T, T, bool> _same;
        private readonly Func<T, bool> _isDefault;
        private double _last = double.NegativeInfinity;
        private bool _settled;

        public OrderLogs(Func<T, T, bool> same, Func<T, bool> isDefault = null)
        {
            _same = same;
            _isDefault = isDefault;
        }

        /*
         * Camera `id` takes `order` at game time `now`, NaN while that cannot
         * be read. Returns the order that stands: the one already there when
         * they say the same, or whatever it says when `yields` is set. Only a
         * camera with no order takes one that yields.
         */
        public T Give(uint id, T order, double now, bool yields = false)
        {
            if (!_logs.TryGetValue(id, out var log)) _logs[id] = log = new Log();
            if (double.IsNaN(now))
            {
                log.Waiting = order;
                log.WaitingYields = yields;
                return order;
            }
            Arrive(now);
            log.Waiting = null;
            if (yields && log.Entries.Count > 0) return log.Entries[log.Entries.Count - 1].Order;
            return Note(log, order, now);
        }

        private T Note(Log log, T order, double now)
        {
            var entries = log.Entries;
            int last = entries.Count - 1;
            if (last >= 0 && _same(entries[last].Order, order)) return entries[last].Order;
            if (last >= 0 && entries[last].Ut >= now)
            {
                entries.RemoveAt(last--);
                if (last >= 0 && _same(entries[last].Order, order)) return entries[last].Order;
            }
            if (last < 0 && _isDefault != null && _isDefault(order)) return order;
            if (entries.Count >= MaxEntries)
            {
                entries.RemoveRange(0, MaxEntries / 4);
                log.CutUt = entries[0].Ut;
            }
            entries.Add(new Entry { Ut = now, Order = order });
            return order;
        }

        /* The order camera `id` stood under at `ut` and when it was given; false when it has none. */
        public bool TryAt(uint id, double ut, out T order, out double givenUt)
        {
            order = null;
            givenUt = double.NaN;
            if (!_logs.TryGetValue(id, out var log) || log.Entries.Count == 0) return false;
            int i = Math.Max(0, IndexAt(log.Entries, ut));
            order = log.Entries[i].Order;
            givenUt = log.Entries[i].Ut;
            return true;
        }

        /* The last entry at or before `ut`, -1 when all came after. */
        private static int IndexAt(List<Entry> entries, double ut)
        {
            int lo = 0, hi = entries.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (entries[mid].Ut <= ut)
                {
                    found = mid;
                    lo = mid + 1;
                }
                else hi = mid - 1;
            }
            return found;
        }

        /* Whether the cap dropped the order camera `id` stood under at `ut`, so nothing says how it was seen then. */
        public bool CutBefore(uint id, double ut) => _logs.TryGetValue(id, out var log) && ut < log.CutUt;

        /* Every order kept for camera `id`, oldest first. */
        public void Kept(uint id, List<T> into)
        {
            into.Clear();
            if (!_logs.TryGetValue(id, out var log)) return;
            foreach (var e in log.Entries) into.Add(e.Order);
            if (log.Waiting != null) into.Add(log.Waiting);
        }

        /* A scene is loading: until the next Settle the game's clock cannot be trusted, and an order the last scene left waiting was never taken. */
        public void Unsettle()
        {
            _settled = false;
            foreach (var log in _logs.Values) log.Waiting = null;
        }

        /* Once a frame, with the game's clock at `now`. */
        public void Settle(double now)
        {
            if (double.IsNaN(now)) return;
            Arrive(now);
            if (_settled) return;
            _settled = true;
            foreach (var log in _logs.Values)
            {
                if (log.Waiting == null) continue;
                if (!log.WaitingYields || log.Entries.Count == 0) Note(log, log.Waiting, now);
                log.Waiting = null;
            }
        }

        /*
         * Game time is `now`. When it ran back, nothing after it happened.
         * Within a scene the order that stood still does, from now; a new
         * scene's cameras say their own.
         */
        private void Arrive(double now)
        {
            if (now < _last)
            {
                foreach (var log in _logs.Values)
                {
                    var entries = log.Entries;
                    log.CutUt = Math.Min(log.CutUt, now);
                    int keep = IndexAt(entries, now) + 1;
                    if (keep == entries.Count) continue;
                    var standing = entries[entries.Count - 1].Order;
                    entries.RemoveRange(keep, entries.Count - keep);
                    if (_settled) Note(log, standing, now);
                }
            }
            _last = now;
        }

        /* No instant before `floor` can be shown: what was given before it goes, all but the order that stood then. */
        public void Trim(double floor)
        {
            foreach (var log in _logs.Values)
            {
                int i = IndexAt(log.Entries, floor);
                if (i > 0) log.Entries.RemoveRange(0, i);
            }
        }

        /* A new camera takes the id: what an earlier one under it was told is not its. */
        public void Forget(uint id) => _logs.Remove(id);

        /* Another game: nothing ordered in the last one counts. */
        public void Clear()
        {
            _last = double.NegativeInfinity;
            _logs.Clear();
        }
    }

    /*
     * The members of each list a camera network has been given. A list keeps
     * the very members it was set with, sites and skylines included, while
     * any instant can need it; a new one takes over only those of the list it
     * replaces, so a member removed and added back starts afresh. Unity-free.
     */
    internal sealed class MemberLists<TOrder, TMember> where TOrder : class where TMember : class
    {
        private readonly Func<TMember, string> _asked;
        private readonly Dictionary<TOrder, List<TMember>> _of = new Dictionary<TOrder, List<TMember>>();
        private readonly List<TMember> _all = new List<TMember>();
        private readonly List<TOrder> _scratch = new List<TOrder>();

        /* `asked` names the place a member was asked for. */
        public MemberLists(Func<TMember, string> asked)
        {
            _asked = asked;
        }

        /* Every member some list has, once each. */
        public IReadOnlyList<TMember> All => _all;

        /* `order`, of the places `asked`, is set in place of a list with the members `replaced`; `make` makes the member at an index. */
        public List<TMember> Replace(TOrder order, string[] asked, List<TMember> replaced, Func<int, TMember> make) =>
            Build(order, asked, replaced, null, make);

        /* The members `order` was set with. One from before this scene has none yet, and takes those of the list in force, then those of the list last set. */
        public List<TMember> Of(TOrder order, string[] asked, List<TMember> inForce, List<TMember> last, Func<int, TMember> make) =>
            _of.TryGetValue(order, out var members) ? members : Build(order, asked, inForce, last, make);

        private List<TMember> Build(TOrder order, string[] asked, List<TMember> first, List<TMember> second, Func<int, TMember> make)
        {
            var members = new List<TMember>(asked.Length);
            for (int i = 0; i < asked.Length; i++)
                members.Add(Unused(first, asked[i], members) ?? Unused(second, asked[i], members) ?? make(i));
            _of[order] = members;
            Collect();
            return members;
        }

        private TMember Unused(List<TMember> among, string asked, List<TMember> taken)
        {
            if (among == null) return null;
            foreach (var m in among)
                if (_asked(m) == asked && !taken.Contains(m)) return m;
            return null;
        }

        /* Lets go of every list not in `orders`, and of the members no other has. */
        public void Keep(ICollection<TOrder> orders)
        {
            _scratch.Clear();
            foreach (var order in _of.Keys)
                if (!orders.Contains(order)) _scratch.Add(order);
            if (_scratch.Count == 0) return;
            foreach (var order in _scratch) _of.Remove(order);
            Collect();
        }

        private void Collect()
        {
            var seen = new HashSet<TMember>();
            _all.Clear();
            foreach (var members in _of.Values)
                foreach (var m in members)
                    if (seen.Add(m)) _all.Add(m);
        }
    }

    /*
     * Which craft joined which and when, so an order given before a dock names
     * the craft its own went on as. Unity-free; main thread only.
     */
    internal sealed class CraftMerges
    {
        private struct Merge
        {
            public double Ut;
            public uint From;
            public uint Into;
        }

        private readonly List<Merge> _merges = new List<Merge>();

        /* KSP announces each merge twice, and every camera passes it on; only the first counts. */
        public void Note(uint from, uint into, double ut)
        {
            if (from == into || from == 0 || double.IsNaN(ut)) return;
            Rewind(ut);
            for (int i = _merges.Count - 1; i >= 0 && _merges[i].Ut == ut; i--)
                if (_merges[i].From == from && _merges[i].Into == into) return;
            _merges.Add(new Merge { Ut = ut, From = from, Into = into });
        }

        /* The craft `pid` has become, for an order given at `sinceUt`. */
        public uint Follow(uint pid, double sinceUt)
        {
            if (pid == 0) return 0;
            for (int i = 0; i < _merges.Count; i++)
                if (_merges[i].Ut >= sinceUt && _merges[i].From == pid) pid = _merges[i].Into;
            return pid;
        }

        /* Game time is `ut`: a merge after it has not happened. */
        public void Rewind(double ut)
        {
            int i = _merges.Count;
            while (i > 0 && _merges[i - 1].Ut > ut) i--;
            if (i < _merges.Count) _merges.RemoveRange(i, _merges.Count - i);
        }

        public void Clear() => _merges.Clear();
    }
}
