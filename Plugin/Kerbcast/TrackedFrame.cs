namespace Kerbcast
{
    /*
     * Off rails KSP rebuilds a craft's orbit from where the craft was a tick
     * back, turned into fixed axes under the planetarium rotation standing at
     * that moment. Rebuilt in Update that is the rotation of the tick the
     * position belongs to; rebuilt in FixedUpdate, a body under inverse
     * rotation has already turned the frame for the new tick, and the whole
     * orbit runs that turn ahead: about 3.5 m on Kerbin's surface, on some
     * ticks and not others.
     */
    internal static class TrackedFrame
    {
        /* Rounding a shift may carry when the orbit needs none. */
        public const double FloorM = 0.01;
        /* Ticks of the body's turn a shift may undo before it is taken for a wrong assumption. */
        public const double MaxTicks = 4;

        /* What to add to a read of the orbit, in the ring's axes, to put it
           back on `tracked`, the world position it was rebuilt from, under
           `deRotAtTracked`, the rotation of the tick that position belongs to.
           `readAtTracked` is the orbit's own read at the UT it was rebuilt at. */
        public static DVec3 Shift(DVec3 readAtTracked, DVec3 tracked, DQuat deRotAtTracked) =>
            deRotAtTracked.Rotate(tracked) - readAtTracked;

        /* Whether `shift` is no more than a few ticks of `spin` at `position`:
           anything larger means the frames were not what was assumed, and the
           read is better left as KSP gives it. */
        public static bool Plausible(DVec3 shift, DVec3 spin, DVec3 position, double tick) =>
            shift.Magnitude <= MaxTicks * DVec3.Cross(spin, position).Magnitude * tick + FloorM;
    }
}
