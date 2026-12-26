using System;
using System.Collections.Generic;
using System.Globalization;

namespace Kerbcast
{
    /*
     * Where each part camera was turned and zoomed, kept with the save so a
     * load builds the camera where it was left. Holds the latest aim of every
     * camera seen in this game, and the loaded save's aims for cameras whose
     * craft has not been loaded since, so those come back whenever it is.
     */
    internal sealed class SavedAims
    {
        internal struct Aim
        {
            public uint Part;
            public float Yaw, Pitch, Fov;
        }

        public const string Key = "aim";

        private readonly Dictionary<uint, Aim> _aims = new Dictionary<uint, Aim>();

        public int Count => _aims.Count;

        /* `camera` on the part with flight id `part` is aimed at `yaw`, `pitch`, `fov`. */
        public void Note(uint camera, uint part, float yaw, float pitch, float fov)
        {
            if (!Finite(yaw) || !Finite(pitch) || !Finite(fov)) return;
            _aims[camera] = new Aim { Part = part, Yaw = yaw, Pitch = pitch, Fov = fov };
        }

        public bool TryGet(uint camera, out Aim aim) => _aims.TryGetValue(camera, out aim);

        /*
         * One line per camera for the save, leaving out those whose part is
         * not in `parts`. With no parts known at all every camera is kept, as
         * nothing then says which are gone.
         */
        public List<string> Write(ICollection<uint> parts)
        {
            var inv = CultureInfo.InvariantCulture;
            var lines = new List<string>(_aims.Count);
            bool known = parts != null && parts.Count > 0;
            foreach (var kv in _aims)
            {
                var a = kv.Value;
                if (known && !parts.Contains(a.Part)) continue;
                lines.Add(kv.Key.ToString(inv) + " " + a.Part.ToString(inv) + " "
                    + a.Yaw.ToString("R", inv) + " " + a.Pitch.ToString("R", inv) + " " + a.Fov.ToString("R", inv));
            }
            return lines;
        }

        /*
         * A save's aims in place of any held now, so another game's aims, or
         * ones taken after the save was made, never carry into the load.
         * Returns how many lines could not be read; the rest still load.
         */
        public int Read(IEnumerable<string> lines)
        {
            _aims.Clear();
            int unread = 0;
            if (lines == null) return 0;
            var inv = CultureInfo.InvariantCulture;
            foreach (var line in lines)
            {
                var f = line?.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (f == null || f.Length != 5
                    || !uint.TryParse(f[0], NumberStyles.None, inv, out uint camera)
                    || !uint.TryParse(f[1], NumberStyles.None, inv, out uint part)
                    || !float.TryParse(f[2], NumberStyles.Float, inv, out float yaw)
                    || !float.TryParse(f[3], NumberStyles.Float, inv, out float pitch)
                    || !float.TryParse(f[4], NumberStyles.Float, inv, out float fov)
                    || !Finite(yaw) || !Finite(pitch) || !Finite(fov))
                {
                    unread++;
                    continue;
                }
                _aims[camera] = new Aim { Part = part, Yaw = yaw, Pitch = pitch, Fov = fov };
            }
            return unread;
        }

        public void Clear() => _aims.Clear();

        /* `value` within `min` to `max`, for an aim saved under limits that may since have changed. */
        public static float Within(float value, float min, float max) => value < min ? min : value > max ? max : value;

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }
}
