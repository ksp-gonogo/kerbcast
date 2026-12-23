using System;

namespace Kerbcast
{
    /*
     * Whether a camera showing a recorded instant shows the Sun's glare. The
     * only glare Unity can draw there is stock's, where the Sun is now, so it
     * is shown only while it still lands on the drawn disc of the Sun as it
     * was. The limit is the disc's own angular radius widened by a share of
     * itself, so it holds for a lens near the Sun or far out, and a glare
     * already shown goes only past a wider limit, so a lens near the limit
     * does not flicker it.
     */
    internal static class PastGlareRules
    {
        /* How far past the disc's edge the glare may stand and still be shown, as a share of the disc's angular radius. */
        public const double MarginShare = 0.25;
        /* How much further a glare already shown may drift before it goes, as a share of the disc's angular radius. */
        public const double HoldShare = 0.25;

        /* The angular radius in degrees of a sphere of `radiusM` seen from `distanceM` off its centre; 90 from inside it. */
        public static double DiscRadiusDeg(double radiusM, double distanceM)
        {
            if (!(radiusM > 0) || !(distanceM > radiusM)) return 90;
            return Math.Asin(radiusM / distanceM) * 180 / Math.PI;
        }

        /* Whether a glare `offsetDeg` off the centre of a disc of angular radius `discDeg` is shown, given whether it was last time. */
        public static bool Shows(bool wasShown, double offsetDeg, double discDeg)
        {
            if (double.IsNaN(offsetDeg) || double.IsNaN(discDeg)) return false;
            double on = discDeg * (1 + MarginShare);
            return offsetDeg <= (wasShown ? on + discDeg * HoldShare : on);
        }
    }
}
