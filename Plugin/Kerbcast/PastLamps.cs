using System.Collections.Generic;
using UnityEngine;

namespace Kerbcast
{
    /* The lights stand-ins carry for their craft's own lamps, which light a past picture's layer and are never the present's. */
    internal static class PastLamps
    {
        private static readonly HashSet<Light> s_lamps = new HashSet<Light>();

        public static void Add(Light lamp)
        {
            s_lamps.RemoveWhere(l => l == null);
            s_lamps.Add(lamp);
        }

        public static bool Owns(Light light) => s_lamps.Contains(light);
    }
}
