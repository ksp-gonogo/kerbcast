using System;
using UnityEngine;

namespace Kerbcast
{
    /*
     * The light a recorded instant is drawn in. Stock lights the scene once a
     * frame for the main camera and the active craft: the Sun's direction and
     * brightness from where the main camera is (Sun.LateUpdate), the ambient
     * light from the air around the active craft (DynamicAmbientLight.Update),
     * the water's tint from whether the main camera is under it
     * (UnderwaterFog.LateUpdate). None of that is true of a camera
     * showing where its craft was, so this works the same values out from the
     * lens and holds them from before the first layer until after the last.
     *
     * Hold and Release pair up around one camera's frame, Release in a
     * finally, and Release puts back exactly what Hold replaced. PicturePass
     * turns the same Sun to each body for the scaled layer alone and returns
     * it to what it found, which is what this holds.
     *
     * It needs no active craft and no flight scene.
     */
    internal static class PastLight
    {
        private static readonly int WaterCameraPosId = Shader.PropertyToID("_LocalCameraPos");
        private static readonly int WaterCameraDirId = Shader.PropertyToID("_LocalCameraDir");
        /* What UnderwaterFog sets for a camera above water. A lens under the sea is fogged by PastHaze instead, the ground with the craft. */
        private static readonly Vector4 Dry = new Vector4(1f, 1f, 1f, 0f);

        private static Transform s_sun;
        private static Quaternion s_sunLocal;
        private static Light s_local;
        private static float s_localIntensity;
        private static bool s_localEnabled;
        private static Light s_scaled;
        private static bool s_scaledEnabled;
        private static bool s_ambientHeld;
        private static Color s_ambient;
        private static bool s_waterHeld;
        private static Vector4 s_waterPos, s_waterDir;

        /* The Sun as the held frame draws it, the body the lens is over, and whether that body hides the Sun from the lens. */
        public static bool Held { get; private set; }
        public static DVec3 SunCentre { get; private set; }
        public static bool SunHidden { get; private set; }

        /* The cosine of the Sun's angle from straight up over the lens, NaN while nothing is held. */
        public static double SunUp { get; private set; } = double.NaN;

        /*
         * Lights the scene for a lens at `eye` over `body`, whose drawn centre
         * is where the body stands, with the Sun drawn at `sun`, both in world
         * space.
         */
        public static void Hold(DVec3 eye, CelestialBody body, DVec3 sun)
        {
            Release();
            Held = true;
            SunCentre = sun;
            var centre = new DVec3(body.position.x, body.position.y, body.position.z);
            SunHidden = !body.isStar && PastLens.Behind(eye, sun, centre, body.Radius);
            SunUp = DVec3.Dot((eye - centre).Normalized, (sun - eye).Normalized);
            HoldSun(eye, body, centre, sun);
            HoldAmbient(AirAt(body, (eye - centre).Magnitude - body.Radius));
            s_waterPos = Shader.GetGlobalVector(WaterCameraPosId);
            s_waterDir = Shader.GetGlobalVector(WaterCameraDirId);
            s_waterHeld = true;
            Shader.SetGlobalVector(WaterCameraPosId, Dry);
            Shader.SetGlobalVector(WaterCameraDirId, Dry);
        }

        private static void HoldSun(DVec3 eye, CelestialBody body, DVec3 centre, DVec3 sun)
        {
            var stock = Sun.Instance;
            var ahead = (eye - sun).Normalized;
            if (stock == null || !(ahead.Magnitude > 0)) return;
            s_sun = stock.transform;
            s_sunLocal = s_sun.localRotation;
            s_sun.forward = new Vector3((float)ahead.X, (float)ahead.Y, (float)ahead.Z);
            if (!stock.useLocalSpaceSunLight) return;
            s_scaled = ScaledSunLightHelper.GetScaledSunLight();
            if (s_scaled != null)
            {
                s_scaledEnabled = s_scaled.enabled;
                s_scaled.enabled = true;
            }
            s_local = stock.sunLight;
            if (s_local == null) return;
            s_localIntensity = s_local.intensity;
            s_localEnabled = s_local.enabled;
            double day = 1;
            if (body != stock.sun)
            {
                var up = eye - centre;
                day = PastLens.DayLight(up.Magnitude - body.Radius, body.Radius, up.Normalized, ahead, stock.fadeStart, stock.fadeEnd);
            }
            s_local.intensity = (float)day * (s_scaled != null ? s_scaled.intensity : s_localIntensity);
            s_local.enabled = true;
        }

        /* The ambient colour of the air `altitudeM` above `body`, and how much of it there is there. */
        private static (Color Colour, float Share) AirAt(CelestialBody body, double altitudeM)
        {
            if (!body.atmosphere || !(altitudeM < body.atmosphereDepth)) return (Color.black, 0f);
            return (body.atmosphericAmbientColor, PastAir.Share(FlightGlobals.getStaticPressure(altitudeM, body), body.GetPressure(0.0)));
        }

        /* DynamicAmbientLight's own sum, for the air around the lens and not the active craft. A scene whose ambient light is fixed keeps it. */
        private static void HoldAmbient((Color Colour, float Share) air)
        {
            var ambient = DynamicAmbientLight.Instance;
            if (ambient == null || ambient.disableDynamicAmbient) return;
            float boost = ambient.boostFactor;
            s_ambient = RenderSettings.ambientLight;
            s_ambientHeld = true;
            var colour = Color.Lerp(ambient.vacuumAmbientColor, air.Colour, air.Share);
            RenderSettings.ambientLight = Color.Lerp(colour, boost >= 0f ? Color.white : Color.black, Mathf.Abs(boost));
        }

        /* Makes `light` the Sun as held, for a layer the Sun itself does not light. False when there is no Sun to copy. */
        public static bool Shape(Light light)
        {
            var stock = Sun.Instance;
            var from = stock != null ? stock.sunLight : null;
            if (!Held || from == null) return false;
            light.transform.rotation = stock.transform.rotation;
            light.color = from.color;
            light.intensity = from.intensity;
            light.bounceIntensity = from.bounceIntensity;
            light.renderMode = from.renderMode;
            light.shadows = from.shadows;
            light.shadowStrength = from.shadowStrength;
            light.shadowResolution = from.shadowResolution;
            light.shadowCustomResolution = from.shadowCustomResolution;
            light.shadowNearPlane = from.shadowNearPlane;
            /* Stock widens the live light's as the main camera zooms out. */
            light.shadowBias = stock.shadowBiasFlight;
            light.shadowNormalBias = stock.shadowNmlBiasZero;
            return true;
        }

        /* Puts every value Hold replaced back as it was, however far Hold got. */
        public static void Release()
        {
            Held = false;
            SunHidden = false;
            SunUp = double.NaN;
            if (s_sun != null) s_sun.localRotation = s_sunLocal;
            s_sun = null;
            if (s_local != null)
            {
                s_local.intensity = s_localIntensity;
                s_local.enabled = s_localEnabled;
            }
            s_local = null;
            if (s_scaled != null) s_scaled.enabled = s_scaledEnabled;
            s_scaled = null;
            if (s_ambientHeld) RenderSettings.ambientLight = s_ambient;
            s_ambientHeld = false;
            if (s_waterHeld)
            {
                Shader.SetGlobalVector(WaterCameraPosId, s_waterPos);
                Shader.SetGlobalVector(WaterCameraDirId, s_waterDir);
            }
            s_waterHeld = false;
        }
    }
}
