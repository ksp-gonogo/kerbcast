using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* The recorded craft that carried a part at an instant, and the part's place in it: Track's state at that instant is
       the point Composition's centre of mass follows, and Composition.Parts[Index] is the part. */
    internal readonly struct PartHolder
    {
        public readonly HistoryTrack Track;
        public readonly Composition Composition;
        public readonly int Index;

        public PartHolder(HistoryTrack track, Composition composition, int index)
        {
            Track = track;
            Composition = composition;
            Index = index;
        }

        public uint CraftPid => Track != null ? Track.Pid : 0u;
        public PartRecord Part => Composition.Parts[Index];
    }

    internal sealed partial class LightHistory
    {
        /* A stretch over which one craft's record says it carried the part. */
        private struct HolderSpan
        {
            public double From, To;
            /* Whether To itself is outside the stretch: a later record starts there. */
            public bool OpenEnd;
            /* Covers the tick or so of a split or a dock that no craft's own record does. */
            public bool Bridge;
            public PartHolder Holder;

            public bool Covers(double ut) => ut >= From && (ut < To || (ut == To && !OpenEnd));
        }

        /* Per part asked for, dropped whenever a track, a composition or an identity event changes: the craft are searched
           once per change, not once per frame. */
        private readonly Dictionary<uint, List<HolderSpan>> _holders = new Dictionary<uint, List<HolderSpan>>();

        private void HoldersChanged()
        {
            if (_holders.Count > 0) _holders.Clear();
        }

        /*
         * Which recorded craft held part `partPid` at `ut`, through staging,
         * docking, undocking and a craft id used again. Where two records
         * claim it, the later one is right. Just after a split the parent
         * still answers until the new craft has a state, and where the parent
         * ended at the split, as in a break-up, the new craft answers from its
         * first state. Just after a dock the survivor does from its first
         * record with the part in. A bridged holder's own state starts after
         * `ut`, so read it at its track's StartUt. False
         * where no recorded craft had it, or before the ring's floor.
         */
        public bool TryHolderAt(uint partPid, double ut, out PartHolder holder)
        {
            holder = default;
            if (partPid == 0 || double.IsNaN(ut) || ut < FloorUt) return false;
            if (!_holders.TryGetValue(partPid, out var spans)) _holders[partPid] = spans = HolderSpans(partPid);
            for (int i = spans.Count - 1; i >= 0; i--)
            {
                if (!spans[i].Covers(ut)) continue;
                holder = spans[i].Holder;
                return true;
            }
            return false;
        }

        /* The latest instant no later than `until` at which some recorded craft held part `partPid`, NaN where none did. */
        public double LastHeldUt(uint partPid, double until)
        {
            double best = double.NaN;
            if (partPid == 0 || !(until >= FloorUt)) return best;
            if (!_holders.TryGetValue(partPid, out var spans)) _holders[partPid] = spans = HolderSpans(partPid);
            foreach (var s in spans)
            {
                double at = Math.Min(until, s.To);
                if (!s.Covers(at)) at = Math.Max(s.From, at - HeldStepS);
                if (!s.Covers(at)) at = s.From;
                if (s.Covers(at) && at >= FloorUt && at <= until && !(at <= best)) best = at;
            }
            return best;
        }

        /* How far before a stretch's open end LastHeldUt looks for an instant inside it. */
        private const double HeldStepS = 1e-3;

        /*
         * A module of part `partPid` at `ut`, on whichever craft carried it
         * then, by the rules of TryHolderAt. False where no craft carried it,
         * or nothing was ever recorded of the module.
         */
        public bool TryPartStateAt(uint partPid, byte module, StateChannel channel, double ut, out float value)
        {
            value = 0;
            if (!TryHolderAt(partPid, ut, out var held) || held.Track.States == null) return false;
            /* Just after a dock the survivor answers from its first record with the part, which is where its looks start. */
            double from = double.NegativeInfinity, until = double.PositiveInfinity;
            return held.Track.States.TryRead(partPid, module, channel, Math.Max(ut, held.Composition.Ut), out value, ref from, ref until);
        }

        /*
         * Parts new to a craft bring how they last looked from the craft they
         * were on, so its own record has them from its first instant, whenever
         * its parts are next looked at, and never as they were before they
         * left it an earlier time. Only from the craft it came off or that
         * docked to it: a relaunch can use a part's id again.
         */
        private void CarryStates(HistoryTrack t, PartRecord[] before, PartRecord[] parts, double ut)
        {
            HashSet<uint> arrived = null;
            Dictionary<ulong, MotionLine> last = null;
            foreach (var s in _tracks.Values)
            {
                if (s == t || s.IsBody || s.States == null || !GaveParts(s, t)) continue;
                if (arrived == null)
                {
                    arrived = new HashSet<uint>();
                    foreach (var p in parts) arrived.Add(p.Pid);
                    if (before != null) foreach (var p in before) arrived.Remove(p.Pid);
                    last = new Dictionary<ulong, MotionLine>();
                }
                if (arrived.Count == 0) return;
                foreach (var kv in s.States.Lines)
                    if (arrived.Contains(PartStateHistory.PartOf(kv.Key)) && kv.Value.LastUt <= ut
                        && (!last.TryGetValue(kv.Key, out var other) || other.LastUt < kv.Value.LastUt)) last[kv.Key] = kv.Value;
            }
            if (last == null) return;
            foreach (var kv in last)
            {
                if (t.States != null && t.States.Lines.TryGetValue(kv.Key, out var own) && own.LastUt >= kv.Value.LastUt) continue;
                AddState(t, PartStateHistory.PartOf(kv.Key), PartStateHistory.ModuleOf(kv.Key), PartStateHistory.ChannelOf(kv.Key),
                    kv.Value.ValueAt(kv.Value.Count - 1, 0), true, ut);
            }
        }

        /* Whether `t` came off the craft of `s`, or `s` docked to it, directly or through another. */
        private bool GaveParts(HistoryTrack s, HistoryTrack t)
        {
            if (t.ParentPid != 0 && (s.Pid == t.ParentPid || CameOff(t.ParentPid, s.Pid))) return true;
            for (int guard = 0; guard < 8 && s != null && s.EndKind == IdentityKind.MergedInto && s.Ended; guard++)
            {
                uint survivor = 0;
                foreach (var e in s.Events) if (e.Kind == IdentityKind.MergedInto) survivor = e.Other;
                if (survivor == t.Pid) return true;
                s = Track(CraftKey(survivor));
            }
            return false;
        }

        /* Whether craft `pid` came off `ancestor`, in one split or several. */
        public bool CameOff(uint pid, uint ancestor)
        {
            if (pid == 0 || ancestor == 0) return false;
            for (int guard = 0; guard < 64 && pid != 0; guard++)
            {
                var t = Track(CraftKey(pid));
                if (t == null || t.ParentPid == 0 || t.ParentPid == pid) return false;
                if (t.ParentPid == ancestor) return true;
                pid = t.ParentPid;
            }
            return false;
        }

        /* Ordered so that the last one covering an instant is the answer: bridges first, then by when each record starts. */
        private List<HolderSpan> HolderSpans(uint partPid)
        {
            var spans = new List<HolderSpan>();
            foreach (var t in _tracks.Values)
                if (!t.IsBody) AddSpans(spans, t, partPid);
            int own = spans.Count;
            for (int i = 0; i < own; i++)
                if (TryBridgeSplit(spans, own, spans[i], out var bridge)) spans.Add(bridge);
            foreach (var t in _tracks.Values)
                if (t.EndKind == IdentityKind.MergedInto && t.Ended && TryBridgeMerge(spans, own, t, out var bridge)) spans.Add(bridge);
            spans.Sort((a, b) => a.Bridge != b.Bridge ? (a.Bridge ? -1 : 1)
                : a.Holder.Composition.Ut != b.Holder.Composition.Ut ? a.Holder.Composition.Ut.CompareTo(b.Holder.Composition.Ut)
                : a.Holder.Track.StartUt.CompareTo(b.Holder.Track.StartUt));
            return spans;
        }

        private static void AddSpans(List<HolderSpan> spans, HistoryTrack t, uint partPid)
        {
            PartRecord[] searched = null;
            int index = -1;
            for (int k = 0; k < t.Compositions.Count; k++)
            {
                var c = t.Compositions[k];
                if (!ReferenceEquals(c.Parts, searched))
                {
                    searched = c.Parts;
                    index = Array.FindIndex(c.Parts, p => p.Pid == partPid);
                }
                if (index < 0) continue;
                bool last = k + 1 == t.Compositions.Count;
                var span = new HolderSpan
                {
                    From = Math.Max(c.Ut, t.StartUt),
                    To = last ? t.EndUt : Math.Min(t.EndUt, t.Compositions[k + 1].Ut),
                    OpenEnd = !last && t.Compositions[k + 1].Ut <= t.EndUt,
                    Holder = new PartHolder(t, c, index),
                };
                /* A part that died is gone from then on, though the record of what was left comes a tick later. */
                foreach (var e in t.Events)
                {
                    if (e.Kind != IdentityKind.PartLoss || e.Other != partPid || e.Ut < c.Ut || e.Ut >= span.To) continue;
                    span.To = e.Ut;
                    span.OpenEnd = false;
                    break;
                }
                /* A craft with no state yet starts at infinity, which is where the parent's bridge then ends. */
                if (span.From <= span.To) spans.Add(span);
            }
        }

        /* From the end of the parent's record of the part to the split craft's first state. */
        private bool TryBridgeSplit(List<HolderSpan> spans, int own, in HolderSpan child, out HolderSpan bridge)
        {
            bridge = default;
            var t = child.Holder.Track;
            if (t.ParentPid == 0) return false;
            int from = -1;
            for (int i = 0; i < own; i++)
            {
                var s = spans[i];
                if (s.Holder.Track == t)
                {
                    /* Only the craft's first record of the part follows the split. */
                    if (s.Holder.Composition.Ut < child.Holder.Composition.Ut) return false;
                    continue;
                }
                if (!s.OpenEnd || s.To > child.From || (s.Holder.Track.Pid != t.ParentPid && !CameOff(t.ParentPid, s.Holder.Track.Pid))) continue;
                if (from < 0 || s.To > spans[from].To) from = i;
            }
            if (from < 0) return TryBridgeBreakUp(spans, own, child, out bridge);
            var parent = spans[from].Holder;
            bridge = new HolderSpan
            {
                From = spans[from].To,
                To = Math.Min(child.From, parent.Track.EndUt),
                OpenEnd = child.From <= parent.Track.EndUt,
                Bridge = true,
                Holder = parent,
            };
            return bridge.From < bridge.To || TryBridgeBreakUp(spans, own, child, out bridge);
        }

        /*
         * From the end of a parent that ended where the part came off it, as
         * a craft breaking up does, to the split craft's first state: the
         * split craft answers there from its first record, since the parent
         * has none of its own after its end. A part that died with the parent
         * is not bridged, nor is one whose parent docked away.
         */
        private bool TryBridgeBreakUp(List<HolderSpan> spans, int own, in HolderSpan child, out HolderSpan bridge)
        {
            bridge = default;
            var t = child.Holder.Track;
            int from = -1;
            for (int i = 0; i < own; i++)
            {
                var s = spans[i];
                var p = s.Holder.Track;
                if (p == t || s.OpenEnd || s.Bridge || s.To != p.EndUt || !p.Ended || p.EndKind == IdentityKind.MergedInto || s.To > child.From) continue;
                if (p.Pid != t.ParentPid && !CameOff(t.ParentPid, p.Pid)) continue;
                if (Died(p, s.Holder.Part.Pid, s.To)) continue;
                if (from < 0 || s.To > spans[from].To) from = i;
            }
            if (from < 0 || double.IsPositiveInfinity(child.From)) return false;
            bridge = new HolderSpan
            {
                From = spans[from].To,
                To = child.From,
                OpenEnd = true,
                Bridge = true,
                Holder = child.Holder,
            };
            return bridge.From < bridge.To;
        }

        private static bool Died(HistoryTrack t, uint partPid, double ut)
        {
            foreach (var e in t.Events)
                if (e.Kind == IdentityKind.PartLoss && e.Other == partPid && e.Ut <= ut) return true;
            return false;
        }

        /* From the end of a craft that docked to the survivor's first record with the part in. */
        private static bool TryBridgeMerge(List<HolderSpan> spans, int own, HistoryTrack merged, out HolderSpan bridge)
        {
            bridge = default;
            bool held = false;
            uint survivor = 0;
            foreach (var e in merged.Events) if (e.Kind == IdentityKind.MergedInto) survivor = e.Other;
            int next = -1;
            for (int i = 0; i < own; i++)
            {
                var s = spans[i];
                if (s.Holder.Track == merged) held |= !s.OpenEnd && s.To == merged.EndUt;
                else if (s.Holder.Track.Pid == survivor && s.From >= merged.EndUt && (next < 0 || s.From < spans[next].From)) next = i;
            }
            if (!held || next < 0 || double.IsPositiveInfinity(spans[next].From)) return false;
            bridge = new HolderSpan
            {
                From = Math.Max(merged.EndUt, spans[next].Holder.Track.StartUt),
                To = spans[next].From,
                OpenEnd = true,
                Bridge = true,
                Holder = spans[next].Holder,
            };
            return bridge.From < bridge.To;
        }
    }
}
