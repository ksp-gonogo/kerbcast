using System;

namespace Kerbcast
{
    /*
     * One object between a site's renderer and the site itself, as the game
     * left it: whether it is switched on, and whether the site's own
     * distance switching (PQSCity and PQSCity2 levels of detail) owns that
     * switch or the renderers below it.
     */
    internal struct PastSiteNode
    {
        public bool Active;
        /* Switched on and off by distance alone: its own switch says nothing about the building. */
        public bool DistanceObject;
        /* The renderers below it are switched on and off by distance alone. */
        public bool DistanceRenderers;
        /* Metres from the site within which the game shows what it switches; infinite for always. */
        public float Range;
        /* Hangs straight from the site, whose sphere switches all of these off while it is not running. */
        public bool DirectChild;
    }

    /*
     * Which of a site's renderers a picture of the past draws, apart from
     * Unity so it can be tested. A site is drawn as the game shows it now,
     * whatever its distance switching has done for the live camera: that is
     * worked out again for the past lens.
     */
    internal static class PastSiteCull
    {
        /* Things narrower than this many pixels are left out. */
        public const double MinPx = 0.5;

        /*
         * Whether a renderer the game holds `enabled`, below `chain` (its own
         * object first, up to the site's child), is part of the site as it
         * stands now, and the range within which it shows. `heldOff` is that
         * the site's sphere has switched its children off for now, which says
         * nothing of the buildings.
         */
        public static bool Shown(bool enabled, PastSiteNode[] chain, int count, bool heldOff, out float range)
        {
            range = float.PositiveInfinity;
            bool switched = false;
            bool shown = true;
            for (int i = 0; i < count; i++)
            {
                var n = chain[i];
                if (n.DistanceObject || n.DistanceRenderers) range = Math.Min(range, n.Range);
                if (n.DistanceRenderers) switched = true;
                if (n.DistanceObject || (n.DirectChild && heldOff)) continue;
                if (!n.Active) shown = false;
            }
            return shown && (enabled || switched);
        }

        /*
         * Picks what a camera draws of one site. Per renderer: `centres`
         * (three floats), `radii` and `ranges` in the site's own axes, with
         * `ranges` from the farthest to the nearest, and `layers`, the layer
         * the game draws it on. `toView` (twelve: a 3x3 matrix by rows, then
         * a translation) takes the site's axes to the camera's, x right, y up,
         * z ahead. `distanceM` is from the lens to the site, which the ranges
         * are measured from; `seen` is the layers the live camera draws.
         * Writes the chosen indices to `into` and returns how many.
         */
        public static int Pick(float[] centres, float[] radii, float[] ranges, int[] layers, int count, double[] toView,
            double tanH, double tanV, double distanceM, double radPerPx, int seen, int[] into)
        {
            double nh = Math.Sqrt(1 + tanH * tanH), nv = Math.Sqrt(1 + tanV * tanV);
            int n = 0;
            for (int i = 0; i < count; i++)
            {
                if (!(ranges[i] > distanceM)) break;
                if ((seen & (1 << layers[i])) == 0) continue;
                double cx = centres[3 * i], cy = centres[3 * i + 1], cz = centres[3 * i + 2];
                double x = toView[0] * cx + toView[1] * cy + toView[2] * cz + toView[9];
                double y = toView[3] * cx + toView[4] * cy + toView[5] * cz + toView[10];
                double z = toView[6] * cx + toView[7] * cy + toView[8] * cz + toView[11];
                double r = radii[i];
                if (z < -r) continue;
                if ((Math.Abs(x) - z * tanH) / nh > r) continue;
                if ((Math.Abs(y) - z * tanV) / nv > r) continue;
                double d = Math.Sqrt(x * x + y * y + z * z);
                if (d > r && radPerPx > 0 && 2 * r < MinPx * radPerPx * d) continue;
                into[n++] = i;
            }
            return n;
        }

        /*
         * Whether a whole site is out of a lens's reach: its nearest point
         * past `farM`, the lens no nearer than the farthest `range` it shows
         * within, or all of it under the horizon of the body's sea-level
         * sphere, `bodyR` round. `lensR` and `siteR` are their distances from
         * the body's centre, `radiusM` the site's reach from its origin.
         */
        public static bool Away(double lensR, double siteR, double distanceM, double bodyR, double radiusM, double farM, double range)
        {
            double nearest = distanceM - radiusM;
            if (nearest > farM || !(range > distanceM)) return true;
            double top = siteR + radiusM;
            double horizon = Math.Sqrt(Math.Max(0, lensR * lensR - bodyR * bodyR)) + Math.Sqrt(Math.Max(0, top * top - bodyR * bodyR));
            return nearest > horizon;
        }

        /* Orders renderers by range, farthest first, so a lens's range cuts the list in one place. */
        public static int[] ByRange(float[] ranges, int count)
        {
            var order = new int[count];
            for (int i = 0; i < count; i++) order[i] = i;
            Array.Sort(order, (a, b) =>
            {
                int c = ranges[b].CompareTo(ranges[a]);
                return c != 0 ? c : a.CompareTo(b);
            });
            return order;
        }
    }
}
