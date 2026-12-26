using Kerbcast.Api;

namespace Kerbcast
{
    /*
     * One camera's recorded-instant frames that went wrong: what such a frame
     * goes out as, and when its error is logged. The camera's other errors
     * pace their log by a streak that any frame reaching the feed ends, and a
     * failed recorded instant still sends one, so these keep a pace of their
     * own.
     */
    internal sealed class PastFailures
    {
        public const double LogEveryS = 10;

        private double _loggedAt = double.NegativeInfinity;
        private int _unlogged;

        /* What a recorded instant is sent as after its draw: `placed` when it could not be placed, Unknown when the draw sent nothing, None when it went out. */
        public static UndrawnReason Undrawn(UndrawnReason placed, bool published) =>
            placed != UndrawnReason.None ? placed : published ? UndrawnReason.None : UndrawnReason.Unknown;

        /* Whether an error at `now`, in seconds, is logged, and how many were not since the last that was. */
        public bool Due(double now, out int unlogged)
        {
            unlogged = _unlogged;
            if (now - _loggedAt < LogEveryS)
            {
                _unlogged++;
                return false;
            }
            _loggedAt = now;
            _unlogged = 0;
            return true;
        }
    }
}
