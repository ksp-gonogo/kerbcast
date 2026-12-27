using System;

namespace Kerbcast
{
    /*
     * Which stretch of a camera's recorded path its ground is built ahead
     * for, and when that has to be asked for again, apart from Unity so it
     * can be tested. The record is read only when the answer can have
     * changed: the shown time left the stretch, half of what lies ahead is
     * used up, game time jumped, or the record came to its end.
     */
    internal sealed class PastGroundPath
    {
        /* How far ahead of the shown time ground is prepared, in seconds. */
        public const double AheadS = 120;
        /* How finely the record is read. */
        public const double StepS = 0.5;
        /* A stretch grown by less than this is not worth reading again. */
        public const double LeastS = 1;
        /* At most this many positions: each step, the shown instant and the last. */
        public const int MaxPoints = (int)(AheadS / StepS) + 3;

        private double _from = double.NaN, _to;
        private uint _epoch;

        /*
         * Whether to read the path from `shown` on: `end` is where the record
         * ends, `ended` that it will grow no more, which makes its last
         * instant count for itself, since that is where the craft came down.
         * `epoch` moves whenever game time jumps.
         */
        public bool Due(double shown, double end, bool ended, uint epoch)
        {
            double to = Math.Min(shown + AheadS, end);
            if (double.IsNaN(_from) || epoch != _epoch || shown < _from) return true;
            if (ended && to >= end && _to < end) return true;
            return to - _to >= LeastS && _to - shown < (to - shown) / 2;
        }

        /* The path is another's from here on. */
        public void Forget() => _from = double.NaN;

        /*
         * Reads the path into `points` and returns how many there are. `read`
         * gives the lens's place in its body's own axes at an instant, or
         * null when no ground is drawn then, and `radiusM` that body's radius
         * once it has given one. Positions close together for
         * their height are left out, since they need the same ground, but
         * never the last.
         */
        public int Read(double shown, double end, uint epoch, Func<double, DVec3?> read, Func<double> radiusM, DVec3[] points)
        {
            _from = shown;
            _to = Math.Max(shown, Math.Min(shown + AheadS, end));
            _epoch = epoch;
            int count = 0;
            DVec3? last = null;
            for (int i = 0; ; i++)
            {
                double ut = Math.Min(shown + i * StepS, _to);
                var at = read(ut);
                if (at.HasValue)
                {
                    last = at;
                    if (count == 0 || Apart(points[count - 1], at.Value, radiusM())) points[count++] = at.Value;
                }
                if (ut >= _to) break;
            }
            if (last.HasValue && count > 0 && (last.Value - points[count - 1]).Magnitude > 1) points[count++] = last.Value;
            return count;
        }

        /* Whether two places are far enough apart, for their height, to need different ground. */
        public static bool Apart(DVec3 a, DVec3 b, double radiusM) =>
            (b - a).Magnitude >= Math.Max(100, 0.1 * (b.Magnitude - radiusM));
    }

    /* One slice of time a frame, shared by all the ground being built. */
    internal static class PastGroundBudget
    {
        /* Milliseconds a frame for every camera together. */
        public const double FrameMs = 2;

        /*
         * The slice while a watched camera has no picture to send until its
         * ground is built. Only for those few frames, and spent only while
         * there is still ground to build.
         */
        public const double WaitingFrameMs = 6;

        public static double For(bool waiting) => waiting ? WaitingFrameMs : FrameMs;

        /*
         * Lets each of `count` take what it needs of `budgetMs`, a different
         * one first each frame. `work` gets an index and what is left, and
         * `clockMs` says how much of it was used.
         */
        public static void Share(int count, int frame, double budgetMs, Func<double> clockMs, Action<int, double> work)
        {
            if (count == 0) return;
            double until = clockMs() + budgetMs;
            for (int i = 0; i < count; i++)
            {
                double left = until - clockMs();
                if (left <= 0) return;
                work((int)(((uint)frame + (uint)i) % (uint)count), left);
            }
        }
    }
}
