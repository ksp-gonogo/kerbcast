using System;

namespace Kerbcast
{
    /*
     * Stock's look under the sea, as sums. Stock's part shaders fade a
     * fragment's colour, before lighting it, toward the body's underwater fog
     * colour by its distance from the camera: up to `_UnderwaterMaxAlbedoFog`
     * at 1 / `_UnderwaterAlbedoDistanceScalar` metres, and no further. They do
     * it only while `_LocalCameraDir.w` is 1, which UnderwaterFog.LateUpdate
     * sets once a frame from the main camera alone. The sky shell fades to the
     * sea's colour by the camera's depth as a share of the body's ocean fog
     * depth (AtmosphereFromGround's `_fCamHeightUnderwater`).
     */
    internal static class WaterFog
    {
        /* Whether a lens `altitudeM` above sea level is under the sea, as UnderwaterFog judges the main camera: below it, over a body with an ocean. */
        public static bool Under(bool ocean, double altitudeM) => ocean && altitudeM < 0;

        /* AtmosphereFromGround's `_fCamHeightUnderwater` for a lens `depthM` under the shell's surface: its share of the depth whose reciprocal is `depthRecip`, none above the surface. */
        public static float SkyDepth(double depthM, float depthRecip) => depthM >= 0 ? Math.Min((float)depthM * depthRecip, 1f) : 0f;

        /*
         * Where Unity's linear fog, starting at the camera, must end to fade
         * as stock's part shaders do under the sea, `maxFog` at 1 / `perMetre`
         * metres along a straight line from none at the camera: the same line,
         * which goes on to all fog a little farther out where stock's stays at
         * `maxFog`. False for no fog to stand for.
         */
        public static bool LinearEnd(float perMetre, float maxFog, out double endM)
        {
            endM = 0;
            if (!(perMetre > 0) || !(maxFog > 0) || float.IsInfinity(perMetre)) return false;
            endM = 1.0 / ((double)perMetre * Math.Min(1f, maxFog));
            return !double.IsInfinity(endM);
        }
    }
}
