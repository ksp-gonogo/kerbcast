using System;
using System.Globalization;

namespace Kerbcast
{
    /*
     * Three numbers from a save's text: "x,y,z" as ConfigNode writes them, or
     * "(x, y, z)" as a persistent Vector3 field such as
     * ModuleWheelSuspension.suspensionPos is saved. ConfigNode.ParseVector3
     * throws on the brackets.
     */
    internal static class SavedVector
    {
        private static readonly char[] Separators = { ',', ' ', '\t' };

        /* False, with zeros, unless the text holds exactly three finite numbers. */
        public static bool TryParse(string text, out float x, out float y, out float z)
        {
            x = y = z = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string inner = text.Trim();
            if (inner.Length >= 2 && inner[0] == '(' && inner[inner.Length - 1] == ')') inner = inner.Substring(1, inner.Length - 2);
            var pieces = inner.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length != 3 || !Finite(pieces[0], out float a) || !Finite(pieces[1], out float b) || !Finite(pieces[2], out float c)) return false;
            x = a;
            y = b;
            z = c;
            return true;
        }

        private static bool Finite(string piece, out float value) =>
            float.TryParse(piece, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
