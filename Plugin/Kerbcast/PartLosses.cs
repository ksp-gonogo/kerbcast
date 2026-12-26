namespace Kerbcast
{
    /*
     * Which dying parts were destroyed, from what the game announces. KSP
     * says a part is about to die for a crash and for a launch clamp cleared
     * away alike, so the cause has to be read from what came just before:
     * every explosion (a crash, heat, pressure, acceleration, a mission
     * action) is announced and then kills its part within the same call, and
     * takes the small parts that hang on it without physics of their own
     * along. A part broken by hitting water dies with no explosion, but is
     * marked. Anything else, recovery, storing, boarding and unloading
     * included, is not a loss Kerbcast saw. `TPart` is any part identity.
     */
    internal sealed class PartLosses<TPart> where TPart : class
    {
        private bool _announced;
        private TPart _exploding;

        /* An explosion was announced; the part it is about dies next. */
        public void Explosion() => _announced = true;

        /* `part` is about to die: whether it is being destroyed. `brokenByWater` is the game's own mark. */
        public bool WillDie(TPart part, bool brokenByWater)
        {
            bool destroyed = _exploding != null || _announced || brokenByWater;
            _announced = false;
            if (_exploding != null || !destroyed) return destroyed;
            _exploding = part;
            return true;
        }

        /* `part` has died, and with it all it took along. */
        public void Died(TPart part)
        {
            if (ReferenceEquals(part, _exploding)) _exploding = null;
        }

        /* Between frames nothing is dying: whatever a throw left unfinished must not mark the next part. */
        public void Settle()
        {
            _announced = false;
            _exploding = null;
        }
    }
}
