using System;

namespace Kerbcast
{
    /*
     * How far a panel or radiator that follows the Sun has turned about its
     * pivot, in degrees from the rest position it opens in. The game closes a
     * fixed share of the angle left each second, so the turn follows from
     * where the craft and the Sun were, and nothing of it needs recording.
     */
    internal struct PanelTurn
    {
        /* Drawings farther apart than this do not carry on from each other: the feed jumped, or another camera shows another instant. */
        public const double CarryOnS = 1.0;

        private bool _known;
        private double _ut;

        public double Degrees { get; private set; }

        /*
         * The turn at `ut` for a panel open since `openSince`, negative
         * infinity when it was open before anything known, with the Sun at
         * `target`. Carries on from the last drawing just before; after a jump
         * the Sun is taken to have stood at `target` since the panel opened.
         */
        public void Open(double target, double openSince, double speed, double ut)
        {
            double dt = ut - _ut;
            if (_known && dt >= 0 && dt <= CarryOnS) Degrees = Wrap(Degrees + Wrap(target - Degrees) * Share(speed, dt));
            else Degrees = Wrap(target) * Share(speed, Math.Max(0, ut - openSince));
            _known = true;
            _ut = ut;
        }

        /* The turn at `ut` for a panel `position` of the way open: back at rest by the time it is shut, and still there while it opens. */
        public void Moving(double position, double ut)
        {
            double dt = ut - _ut;
            bool carriesOn = _known && dt >= 0 && dt <= CarryOnS && position > 0;
            Degrees = carriesOn ? Degrees * (1 - Share(1 - position, dt)) : 0;
            _known = true;
            _ut = ut;
        }

        /* The turn the game gave the panel at `ut`, recorded: drawings after it carry on from there. */
        public void Recorded(double degrees, double ut)
        {
            Degrees = Wrap(degrees);
            _known = true;
            _ut = ut;
        }

        /* How far a pivot turned to `current` stands from `rest` about its own up axis, in degrees, each rotation given as x, y, z and w. */
        public static double About(double rx, double ry, double rz, double rw, double cx, double cy, double cz, double cw)
        {
            double y = rw * cy - ry * cw - rz * cx + rx * cz;
            double w = rw * cw + rx * cx + ry * cy + rz * cz;
            return Wrap(2 * Math.Atan2(y, w) * 180 / Math.PI);
        }

        private static double Share(double speed, double seconds) => 1 - Math.Exp(-Math.Max(0, speed) * seconds);

        private static double Wrap(double degrees)
        {
            degrees %= 360;
            return degrees > 180 ? degrees - 360 : degrees <= -180 ? degrees + 360 : degrees;
        }
    }
}
