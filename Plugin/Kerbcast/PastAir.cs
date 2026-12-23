using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* A recorded instant seen from inside an atmosphere: what the air there does to the picture, and what stands in the way of drawing it. */
    internal static class PastAir
    {
        /* Mods that replace stock's sky or add clouds, by assembly. They work theirs out for the main camera's place and moment. */
        private static readonly string[] s_skyMods = { "scatterer", "EVEManager", "ShaderLoader" };

        /*
         * Stock's measure of how much of a body's ambient colour an eye is
         * in, from DynamicAmbientLight: the pressure there as a share of the
         * pressure at sea level, 0 to 1.
         */
        public static float Share(double pressure, double seaLevelPressure)
        {
            double share = pressure / seaLevelPressure;
            return !(pressure > 0) || !(seaLevelPressure > 0) ? 0f : (float)Math.Min(1, share);
        }

        /* The first of the loaded assemblies that draws a sky of its own, or null. */
        public static string SkyMod(IEnumerable<string> assemblies)
        {
            foreach (var name in assemblies)
                foreach (var mod in s_skyMods)
                    if (string.Equals(name, mod, StringComparison.OrdinalIgnoreCase)) return name;
            return null;
        }
    }
}
