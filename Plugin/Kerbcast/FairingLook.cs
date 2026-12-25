using System;

namespace Kerbcast
{
    /*
     * A procedural fairing as recorded: whether its shell stands, how many
     * sides it is split into, and its cross sections from the base up, each a
     * height and a radius as ModuleProceduralFairing saves them. The game
     * builds the shell in flight from these alone, so a stand-in can build it
     * the same way. Jettisoning its panels empties its sections, so a shell
     * stands while it has two or more. A shell with more sections than
     * MaxSections keeps its lowest ones.
     */
    internal static class FairingLook
    {
        public const float Jettisoned = 0f;
        public const float Standing = 1f;
        public const int MaxSections = 16;

        /* The module's flight state once its panels have gone. */
        public const string DeployedState = "st_flight_deployed";

        public static float Of(bool standing, int sections) => standing && sections >= 2 ? Standing : Jettisoned;

        public static bool IsStanding(float look) => look >= 0.5f;

        public static StateChannel Height(int section) => (StateChannel)((int)StateChannel.FairingShape + 2 * section);

        public static StateChannel Radius(int section) => (StateChannel)((int)StateChannel.FairingShape + 2 * section + 1);

        /* How many sections are recorded of `count`. */
        public static int Kept(int count) => Math.Max(0, Math.Min(count, MaxSections));

        /* A shape as one key, so a stand-in builds its shell again only when the shape has changed. */
        public static string KeyOf(float sides, int count, float[] heights, float[] radii)
        {
            var b = new System.Text.StringBuilder();
            b.Append(sides.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append('|').Append(count);
            for (int i = 0; i < count; i++)
                b.Append('|').Append(heights[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(',').Append(radii[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            return b.ToString();
        }
    }
}
