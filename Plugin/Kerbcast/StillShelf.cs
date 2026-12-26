using System;
using System.Collections.Generic;
using Kerbcast.Api;

namespace Kerbcast
{
    /*
     * The still portraits of kerbals, each with the instant it was taken and
     * the look it shows (suit, helmet). A kerbal gets a new one only when its
     * look changes, and an older one stays for the instants before it.
     * `T` is the image, released through the callback when it is let go.
     * Unity-free; main thread only.
     */
    internal sealed class StillShelf<T> where T : class
    {
        public const int PerKerbal = 3;
        public const int Total = 32;

        private struct Still
        {
            public double Ut;
            public string Look;
            public T Image;
        }

        private readonly Dictionary<string, List<Still>> _kerbals = new Dictionary<string, List<Still>>();
        private readonly Action<T> _release;
        private readonly List<string> _scratch = new List<string>();

        public StillShelf(Action<T> release) { _release = release; }

        public int Count { get; private set; }

        public int CountOf(string kerbal) => kerbal != null && _kerbals.TryGetValue(kerbal, out var list) ? list.Count : 0;

        /* Whether a portrait of `kerbal` looking `look` is wanted: none yet, or the last one taken shows another look. */
        public bool Wants(string kerbal, string look)
        {
            if (string.IsNullOrEmpty(kerbal)) return false;
            if (!_kerbals.TryGetValue(kerbal, out var list) || list.Count == 0) return true;
            return !string.Equals(list[list.Count - 1].Look, look, StringComparison.Ordinal);
        }

        /*
         * Takes in `kerbal`'s portrait `image`, looking `look`, taken at `ut`.
         * A cap only ever drops a still that some other still of the same
         * kerbal, taken earlier, can stand in for, so an instant that showed
         * one portrait never comes to show a later one. Past PerKerbal one of
         * the kerbal's middle stills goes. Past Total a middle still of any
         * kerbal goes, else the latest of a kerbal with two; when every still
         * is its kerbal's only one, the new one is refused and released.
         * Returns whether it was kept.
         */
        public bool Put(string kerbal, string look, double ut, T image)
        {
            if (string.IsNullOrEmpty(kerbal) || image == null || double.IsNaN(ut)) return false;
            if (!_kerbals.TryGetValue(kerbal, out var list)) _kerbals[kerbal] = list = new List<Still>(1);
            int at = list.Count;
            while (at > 0 && list[at - 1].Ut > ut) at--;
            list.Insert(at, new Still { Ut = ut, Look = look, Image = image });
            Count++;
            while (list.Count > PerKerbal)
            {
                int drop = 1;
                if (ReferenceEquals(list[drop].Image, image)) drop++;
                RemoveAt(list, drop);
            }
            while (Count > Total)
            {
                if (DropOne(image)) continue;
                Forget(kerbal, image);
                return false;
            }
            return true;
        }

        /* The portrait for instant `ut`: the latest taken at or before it. Null when there is none, since a later one shows a look that instant had not seen. */
        public T Pick(string kerbal, double ut) => Pick(kerbal, ut, out _);

        public T Pick(string kerbal, double ut, out double takenUt)
        {
            takenUt = double.NaN;
            if (kerbal == null || !_kerbals.TryGetValue(kerbal, out var list) || list.Count == 0) return null;
            int found = -1;
            for (int i = 0; i < list.Count; i++)
                if (list[i].Ut <= ut) found = i;
            if (found < 0) return null;
            takenUt = list[found].Ut;
            return list[found].Image;
        }

        /* Drops what no instant at or after `floor` would be shown: each kerbal keeps the latest taken at or before it, and everything after. */
        public void Trim(double floor)
        {
            if (double.IsNaN(floor) || double.IsNegativeInfinity(floor)) return;
            foreach (var kv in _kerbals)
            {
                var list = kv.Value;
                int keepFrom = 0;
                for (int i = 0; i < list.Count; i++)
                    if (list[i].Ut <= floor) keepFrom = i;
                for (int i = 0; i < keepFrom; i++) RemoveAt(list, 0);
            }
        }

        /* Time went back to `ut`: a portrait taken after it was taken in a timeline that is gone. */
        public void Rewind(double ut)
        {
            _scratch.Clear();
            foreach (var kv in _kerbals)
            {
                var list = kv.Value;
                while (list.Count > 0 && list[list.Count - 1].Ut > ut) RemoveAt(list, list.Count - 1);
                if (list.Count == 0) _scratch.Add(kv.Key);
            }
            foreach (var k in _scratch) _kerbals.Remove(k);
        }

        /* Lets every portrait go, as for another game. */
        public void Clear()
        {
            foreach (var list in _kerbals.Values)
                foreach (var s in list) _release?.Invoke(s.Image);
            _kerbals.Clear();
            Count = 0;
        }

        /* Lets one image go that is no longer usable, such as a texture whose contents were lost. */
        public void Forget(string kerbal, T image)
        {
            if (kerbal == null || !_kerbals.TryGetValue(kerbal, out var list)) return;
            for (int i = list.Count - 1; i >= 0; i--)
                if (ReferenceEquals(list[i].Image, image)) RemoveAt(list, i);
            if (list.Count == 0) _kerbals.Remove(kerbal);
        }

        /* Drops the oldest middle still of any kerbal, else the oldest latest still of a kerbal with two, never `keep`. */
        private bool DropOne(T keep)
        {
            List<Still> from = null;
            int index = -1;
            bool middle = false;
            double oldest = double.PositiveInfinity;
            foreach (var list in _kerbals.Values)
            {
                for (int i = 1; i < list.Count; i++)
                {
                    if (ReferenceEquals(list[i].Image, keep)) continue;
                    bool isMiddle = i < list.Count - 1;
                    if (from != null && (middle && !isMiddle || middle == isMiddle && list[i].Ut >= oldest)) continue;
                    from = list;
                    index = i;
                    middle = isMiddle;
                    oldest = list[i].Ut;
                }
            }
            if (from == null) return false;
            RemoveAt(from, index);
            return true;
        }

        /* The caller drops a kerbal left with none. */
        private void RemoveAt(List<Still> list, int index)
        {
            _release?.Invoke(list[index].Image);
            list.RemoveAt(index);
            Count--;
        }
    }

    /* What a kerbal camera shows for an instant. */
    internal static class CrewStillRules
    {
        /*
         * Why a kerbal camera has no picture for an instant, None when it shows
         * the still: `lightSpeed` whether one is set (needed only for an
         * earlier instant), what the record says of the seat then, and
         * whether a portrait of the kerbal exists.
         */
        public static UndrawnReason Reason(bool lightSpeed, SeatAnswer seat, bool hasStill)
        {
            if (!lightSpeed) return UndrawnReason.NoLightSpeed;
            switch (seat)
            {
                case SeatAnswer.Seated: return hasStill ? UndrawnReason.None : UndrawnReason.NoStill;
                case SeatAnswer.NotSeated: return UndrawnReason.NotSeated;
                default: return UndrawnReason.NoRecord;
            }
        }
    }
}
