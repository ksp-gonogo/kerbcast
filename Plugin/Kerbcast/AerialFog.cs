using System;

namespace Kerbcast
{
    /*
     * Stock's aerial perspective at a viewer, as PQSMod_AerialPerspectiveMaterial
     * computes it each frame from the main camera's altitude over the active
     * sphere and hands it to the terrain and ocean shaders as two globals.
     * Those shaders fog a fragment by its depth from whichever camera draws
     * it, scaled by the air's density at the viewer, so a camera high above
     * the main one needs the values for its own altitude: with the main
     * camera's, the sea it looks down on fogs solid with air as thick as at
     * the main camera.
     */
    internal static class AerialFog
    {
        /*
         * The viewer's altitude in atmosphere depths (`_cameraAltitude`) and
         * the air's density there (`_heightDensityAtViewer`) for a viewer
         * `distanceM` from the centre of a sphere of `radiusM`, with that
         * sphere's `atmosphereDepth` and `heightFalloff`, in stock's own
         * float steps. False, leaving stock's values alone, when either is
         * not a finite number.
         */
        public static bool TryAt(double distanceM, double radiusM, float atmosphereDepth, float heightFalloff, out float altitude, out float density)
        {
            altitude = (float)((distanceM - radiusM) / atmosphereDepth);
            density = (float)Math.Exp((0f - heightFalloff) * altitude);
            return !float.IsNaN(altitude) && !float.IsInfinity(altitude) && !float.IsNaN(density) && !float.IsInfinity(density);
        }

        /*
         * The share of the fog colour stock's terrain shader gives a fragment
         * `depthM` from the camera: 1 - exp(globalDensity * density at the
         * viewer * depth), the sphere's globalDensity being below zero, and
         * never less than none.
         */
        public static double Share(double perMetre, double depthM)
        {
            double x = perMetre * depthM;
            return x > 1e-6 ? 1 - Math.Exp(-x) : Math.Max(0, x * (1 - x / 2));
        }

        /*
         * Where Unity's linear fog, starting at the camera, must end to stand
         * for stock's exponential fog of `perMetre` (-globalDensity times the
         * density at the viewer) seen from `altitudeM` above a sphere of
         * `radiusM`. Of every end, the one whose share strays least from
         * stock's anywhere between the depth straight down and the depth to
         * the horizon: a line agreeing at one depth in between runs out to
         * full fog well short of the horizon from low down. False when there
         * is no fog to stand for.
         */
        public static bool LinearEnd(double perMetre, double altitudeM, double radiusM, out double endM)
        {
            endM = 0;
            if (!(perMetre > 0) || double.IsInfinity(perMetre) || !(radiusM > 0) || double.IsNaN(altitudeM) || double.IsInfinity(altitudeM)) return false;
            double h = Math.Max(1, altitudeM);
            double horizon = Math.Max(h, Math.Sqrt(h * (2 * radiusM + h)));
            /* Agreeing at the nearest depth the line is over stock's everywhere, at the farthest under it, so the best end lies between. */
            double lo = Math.Log(h / Share(perMetre, h)), hi = Math.Log(horizon / Share(perMetre, horizon));
            if (double.IsNaN(lo) || double.IsInfinity(lo) || double.IsNaN(hi) || double.IsInfinity(hi)) return false;
            for (int i = 0; i < 48 && hi - lo > 1e-6; i++)
            {
                double a = lo + (hi - lo) / 3, b = hi - (hi - lo) / 3;
                if (LinearMiss(perMetre, h, horizon, Math.Exp(a)) <= LinearMiss(perMetre, h, horizon, Math.Exp(b))) hi = b;
                else lo = a;
            }
            endM = Math.Exp((lo + hi) / 2);
            return endM > 0 && !double.IsInfinity(endM);
        }

        /*
         * The value stock's planet fade (PQSMod_CelestialBodyTransform
         * .AltitudeFade.DoFade) gives a terrain material at `altitudeM`:
         * `valueStart` up to the fade's start, `valueEnd` from its end, and
         * between them the share of the way through, whatever the two values,
         * as stock has it. The high quality shader's altitudes stand in when
         * set and `shaderQuality` is 2 or more.
         */
        public static double PlanetFade(double altitudeM, float fadeStart, float fadeEnd, float valueStart, float valueEnd,
            float highFadeStart, float highFadeEnd, int shaderQuality)
        {
            float start = highFadeStart > 0f && shaderQuality >= 2 ? highFadeStart : fadeStart;
            float end = highFadeEnd > 0f && shaderQuality >= 2 ? highFadeEnd : fadeEnd;
            if (altitudeM <= start) return valueStart;
            if (altitudeM >= end) return valueEnd;
            return (float)((altitudeM - start) / (end - start));
        }

        /* The most a linear fog ending at `endM` strays from stock's share at depths from `nearM` to `farM`, read at depths evenly spread in ratio. */
        public static double LinearMiss(double perMetre, double nearM, double farM, double endM)
        {
            const int Steps = 64;
            double worst = 0, ratio = farM / nearM;
            for (int i = 0; i <= Steps; i++)
            {
                double d = nearM * Math.Pow(ratio, (double)i / Steps);
                worst = Math.Max(worst, Math.Abs(Math.Min(1, d / endM) - Share(perMetre, d)));
            }
            return worst;
        }

        /*
         * Unity's fog reads a fragment's clip-space depth, not its distance
         * along the view: OpenGL's, (f + n) / (f - n) * d - 2fn / (f - n), or
         * elsewhere the depth from the near plane, f / (f - n) * (d - n). The
         * start and end to give it for fog that starts and ends at `startM`
         * and `endM` along the view, for a camera clipped at `near` and
         * `far`. False for planes that make no camera.
         */
        public static bool ClipFog(double startM, double endM, double near, double far, bool openGl, out float start, out float end)
        {
            start = end = 0;
            if (!(near > 0) || !(far > near) || double.IsInfinity(far)) return false;
            double a = openGl ? (far + near) / (far - near) : far / (far - near);
            double b = openGl ? 2 * far * near / (far - near) : far * near / (far - near);
            start = (float)(a * startM - b);
            end = (float)(a * endM - b);
            return end > start && !float.IsInfinity(end);
        }

        /*
         * The colour a lit fragment fades to. Stock fogs the terrain's colour
         * toward `ramp` before lighting it, so a fragment lit by `light` (the
         * Sun's colour times its intensity) at `sunUp`, the cosine of the
         * Sun's angle from straight up, and by `ambient`, fades to the ramp's
         * colour lit the same way.
         */
        public static (double R, double G, double B) Lit((double R, double G, double B) ramp, (double R, double G, double B) light, double sunUp,
            (double R, double G, double B) ambient)
        {
            double lambert = Math.Max(0, double.IsNaN(sunUp) ? 0 : sunUp);
            return (ramp.R * (light.R * lambert + ambient.R), ramp.G * (light.G * lambert + ambient.G), ramp.B * (light.B * lambert + ambient.B));
        }

        /*
         * A texture's colour at (`u`, `v`) as the GPU's bilinear filter reads
         * it: `rgb` three floats a texel, rows from the bottom, read past its
         * edges as `wrapU` and `wrapV` say.
         */
        public static (double R, double G, double B) Sample(float[] rgb, int width, int height, double u, double v, RampWrap wrapU, RampWrap wrapV)
        {
            if (rgb == null || width <= 0 || height <= 0 || rgb.Length < 3 * width * height || double.IsNaN(u) || double.IsNaN(v)) return (0, 0, 0);
            double x = u * width - 0.5, y = v * height - 0.5;
            double fx = Math.Floor(x), fy = Math.Floor(y);
            double tx = x - fx, ty = y - fy;
            int x0 = Wrap((int)fx, width, wrapU), x1 = Wrap((int)fx + 1, width, wrapU);
            int y0 = Wrap((int)fy, height, wrapV), y1 = Wrap((int)fy + 1, height, wrapV);
            double r = 0, g = 0, b = 0;
            Add(rgb, (y0 * width + x0) * 3, (1 - tx) * (1 - ty), ref r, ref g, ref b);
            Add(rgb, (y0 * width + x1) * 3, tx * (1 - ty), ref r, ref g, ref b);
            Add(rgb, (y1 * width + x0) * 3, (1 - tx) * ty, ref r, ref g, ref b);
            Add(rgb, (y1 * width + x1) * 3, tx * ty, ref r, ref g, ref b);
            return (r, g, b);
        }

        private static void Add(float[] rgb, int at, double weight, ref double r, ref double g, ref double b)
        {
            r += rgb[at] * weight;
            g += rgb[at + 1] * weight;
            b += rgb[at + 2] * weight;
        }

        private static int Wrap(int i, int n, RampWrap mode)
        {
            switch (mode)
            {
                case RampWrap.Repeat:
                    return ((i % n) + n) % n;
                case RampWrap.Mirror:
                    int m = ((i % (2 * n)) + 2 * n) % (2 * n);
                    return m < n ? m : 2 * n - 1 - m;
                case RampWrap.MirrorOnce:
                    return Math.Min(n - 1, i < 0 ? -i - 1 : i);
                default:
                    return Math.Max(0, Math.Min(n - 1, i));
            }
        }
    }

    /* How a texture is read past its edges, numbered as Unity's TextureWrapMode. */
    internal enum RampWrap
    {
        Repeat = 0,
        Clamp = 1,
        Mirror = 2,
        MirrorOnce = 3,
    }
}
