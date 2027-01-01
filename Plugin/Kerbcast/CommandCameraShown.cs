using System;
using Kerbcast.Api;

namespace Kerbcast
{
    /*
     * Whether a command camera's view runs on from the instant it last
     * solved or starts afresh. The instant it shows advances frame by frame
     * as the present does, so the aim's slew, the zoom and every other ease
     * run on it unchanged; only a jump starts them over, as a cut to another
     * site does. Unity-free.
     */
    internal struct ShownRun
    {
        /* Game seconds an instant may move on beyond what its clock's rate gives it and still run on. */
        public const double SlackS = 1.0;

        private bool _began;
        private bool _shown;
        private double _instant;
        private double _present;
        private uint _restarts;

        /*
         * One solve at `instant`, with the present at `present`; `shown` says
         * the instant is an earlier one given by a clock of `rate` with
         * `restarts` so far. True when the view must start afresh: its first
         * solve, a move between the present and an earlier instant, a restart,
         * an instant that went back, or one that moved on further than the
         * clock carried it.
         */
        public bool Step(double instant, double present, bool shown, uint restarts, double rate)
        {
            bool fresh = !_began || shown != _shown;
            if (!fresh && shown)
            {
                double carried = Math.Max(0, present - _present) * Math.Max(1, rate);
                fresh = restarts != _restarts || !(instant >= _instant) || instant - _instant > carried + SlackS;
            }
            _began = true;
            _shown = shown;
            _instant = instant;
            _present = present;
            _restarts = restarts;
            return fresh;
        }
    }

    internal static class ShownCommandRules
    {
        /*
         * Why a command camera cannot show instant `ut`, None when it can:
         * `lightSpeed` whether one is set, `floorUt` the earliest instant the
         * light history holds, `known` whether how the camera was aimed and
         * what it knew then were kept (its orders, and the world model's view
         * at that instant), and `lensPlaced`
         * whether the history places the lens then (true for a site on the
         * ground, which never moves on its body).
         */
        public static UndrawnReason Undrawn(bool lightSpeed, double floorUt, double ut, bool known, bool lensPlaced)
        {
            if (!lightSpeed) return UndrawnReason.NoLightSpeed;
            if (double.IsNaN(ut) || !(ut >= floorUt) || !known || !lensPlaced) return UndrawnReason.NoRecord;
            return UndrawnReason.None;
        }

        /*
         * Whether a network deleted at `deletedUt` still shows at `now`: while
         * its clock (`shown`, at `shownUt`) is at an instant it existed, for
         * as long as history is kept (`keptSeconds`). With no clock, or one at
         * the present, it has nothing left to show.
         */
        public static bool PlaysOut(double deletedUt, double now, bool shown, double shownUt, double keptSeconds) =>
            shown && shownUt < deletedUt && now >= deletedUt && keptSeconds > 0 && now - deletedUt <= keptSeconds;
    }
}
