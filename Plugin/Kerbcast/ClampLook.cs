using System;
using System.Globalization;

namespace Kerbcast
{
    /*
     * A launch clamp as the game stands it on the ground (LaunchClamp.OnStart):
     * its girder stretched by height over its unstretched length, its tower
     * turned upright by a rotation kept with the part, and its anchor at the
     * foot. The rotation is recorded as three numbers, with w never negative
     * so the fourth follows from them. Its release clip is held at the start
     * while the clamp holds a craft and runs to the end once it lets go.
     */
    internal static class ClampLook
    {
        public const float Held = 0f;

        /* The girder's stretch: 1 when the unstretched length is not known, as the game leaves it. */
        public static float ScaleOf(float height, float unstretched) =>
            unstretched > 0 && !float.IsInfinity(unstretched) && !float.IsNaN(height) ? height / unstretched : 1f;

        /* The release clip's place from 0 to 1: at its start while the clamp holds a craft. */
        public static float Of(bool holding, float normalizedTime) =>
            holding || float.IsNaN(normalizedTime) ? Held : Math.Min(1f, Math.Max(0f, normalizedTime));

        /* A rotation as recorded: the same turn with w not negative. */
        public static void Recorded(float x, float y, float z, float w, out float rx, out float ry, out float rz)
        {
            float sign = w < 0 ? -1f : 1f;
            rx = x * sign;
            ry = y * sign;
            rz = z * sign;
        }

        /* The w of a recorded rotation, normalised. False when the three numbers are no part of a unit rotation. */
        public static bool TryTurn(ref float x, ref float y, ref float z, out float w)
        {
            w = 0;
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z)) return false;
            float sq = x * x + y * y + z * z;
            if (sq > 1.0001f) return false;
            if (sq > 1f)
            {
                float n = (float)Math.Sqrt(sq);
                x /= n;
                y /= n;
                z /= n;
                return true;
            }
            w = (float)Math.Sqrt(1f - sq);
            return true;
        }

        private static readonly char[] Separators = { ',', ' ', '\t' };

        /* A rotation as KSPUtil.WriteQuaternion saves it, "x,y,z,w". False, with the identity, unless it holds four finite numbers. */
        public static bool TryParseTurn(string text, out float x, out float y, out float z, out float w)
        {
            x = y = z = 0;
            w = 1;
            if (string.IsNullOrEmpty(text)) return false;
            var pieces = text.Trim().Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length != 4) return false;
            var v = new float[4];
            for (int i = 0; i < 4; i++)
                if (!float.TryParse(pieces[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || float.IsNaN(v[i]) || float.IsInfinity(v[i])) return false;
            x = v[0];
            y = v[1];
            z = v[2];
            w = v[3];
            return true;
        }
    }
}
