namespace Kerbcast
{
    /*
     * A ModuleLight's lamp as recorded: on or off as one number, with its
     * colour and the turn a player gave its head. A blinking lamp counts as
     * on, and its fade in and out is not kept.
     */
    internal static class LightLook
    {
        public const float Off = 0f;
        public const float On = 1f;

        /* How bright a lit lamp shines: ModuleLight drives each light to 1 once it has come up, whatever its model was built with. */
        public const float Intensity = 1f;

        /* The colour a lamp starts with when the save gives none (ModuleLight.defaultColor). */
        public const float DefaultChannel = 0.875f;

        public static float Of(bool on) => on ? On : Off;

        public static bool IsOn(float look) => look >= 0.5f;

        /* A colour channel kept within 0 to 1; one that cannot be read is the default. */
        public static float Channel(float value) =>
            float.IsNaN(value) || float.IsInfinity(value) ? DefaultChannel : value < 0f ? 0f : value > 1f ? 1f : value;

        /* A lamp set to black lights in the default colour, as the game turns it on. */
        public static void Colour(ref float r, ref float g, ref float b)
        {
            r = Channel(r);
            g = Channel(g);
            b = Channel(b);
            if (r == 0f && g == 0f && b == 0f) r = g = b = DefaultChannel;
        }

        /*
         * The Euler angles of a turn by `angle` degrees about the axis
         * `axisName` names, as ModuleLight.GetAngleVector reads it: its first
         * letter is X, Y or Z, and a '-' after it turns the other way. None
         * for any other name.
         */
        public static void Axis(string axisName, float angle, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            if (string.IsNullOrEmpty(axisName) || float.IsNaN(angle) || float.IsInfinity(angle)) return;
            if (axisName.Length > 1 && axisName[1] == '-') angle = -angle;
            switch (char.ToUpperInvariant(axisName[0]))
            {
                case 'X': x = angle; return;
                case 'Y': y = angle; return;
                case 'Z': z = angle; return;
            }
        }
    }
}
