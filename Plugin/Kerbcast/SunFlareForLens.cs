using System.Collections.Generic;
using UnityEngine;

namespace Kerbcast
{
    /*
     * The Sun's lens flare as a lens far from the active craft sees it.
     *
     * Unity draws its built-in lens flares in every camera that has a
     * FlareLayer, whatever the camera's culling mask, and takes a flare's
     * brightness and direction once a frame, not at each camera's render
     * (seen on the Deck: a flare turned or darkened for one render was drawn
     * as before, and a copy kept lit was drawn in the game's own view too).
     * Only switching a flare on or off acts at once, and that fades it in
     * afresh in every camera, the game's own included. So one camera's
     * render cannot have a glare of its own: it can show stock's flare as
     * the frame has it, or none, by its own FlareLayer.
     *
     * This puts stock's flare a short way out from the lens along the lens's
     * own Sun direction for the length of one scaled render and puts it back,
     * which by the above changes nothing drawn; stock's flare is never
     * switched on or off or darkened here.
     *
     * Stock switches the flare off only for a body that hides the Sun from the
     * map camera, which says nothing about a lens on the ground, and relies on
     * the flare's occlusion ray against the planet's scaled collider to hide
     * it at night. The ray starts a hair above that collider and could just as
     * well start inside it, so the lens's own planet is checked here: Begin
     * answers false for a Sun below its horizon, and the camera draws no flare.
     *
     * The Sun's corona billboards get the same turn. Stock faces them to its
     * own scaled camera in FixedUpdate, and far bodies sit close in scaled
     * space, so a lens stands tens of degrees off that direction and sees the
     * coronas as ellipses. For the render they are faced to the lens, with
     * stock's spin kept, and put back after. Nothing is turned when the lens's
     * planet hides the Sun.
     *
     * A camera showing a recorded instant leaves stock's flare alone. The
     * only glare it can show is stock's, where the Sun is now from the lens,
     * off the drawn disc by the angle the Sun has moved since that instant:
     * small for a landed craft, degrees in orbit. It is shown only while it
     * lands on the disc (PastGlareRules), and never for a Sun hidden at that
     * instant.
     */
    internal static class SunFlareForLens
    {
        private const float FallbackDistance = 20f;
        private const int LogLimit = 1;

        private static Transform s_moved;
        private static Vector3 s_was;
        private static Quaternion s_turnWas;
        private static int s_logged;
        private static bool s_failedLogged;
        private static readonly List<SunCoronas> s_scratch = new List<SunCoronas>();
        private static readonly List<Transform> s_turned = new List<Transform>();
        private static readonly List<Quaternion> s_turnedWas = new List<Quaternion>();
        /* How often a camera showing a recorded instant logs where each drawn part of the Sun stands. */
        private const float PastLogSeconds = 10f;
        private static float s_pastLoggedAt = float.NegativeInfinity;

        /*
         * Moves the Sun's flare out from `lens`, a scaled-space position,
         * toward the Sun, and faces its coronas to the lens, ready for the
         * render that follows. False when that render must draw no flare:
         * the lens's planet hides the Sun from it, or, for a recorded
         * instant, stock's glare would miss the drawn disc (PastGlareRules,
         * with `glareWas` this camera's last answer).
         */
        public static bool Begin(Vector3 lens, Vector3 forward, Vector3 lensLocal, bool glareWas)
        {
            End();
            try
            {
                var sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
                if (sun == null) return true;
                /* A camera showing a recorded instant draws the Sun where it was from there. */
                bool past = PastLight.Held;
                var c = PastLight.SunCentre;
                Vector3d sunAt = ScaledSpace.LocalToScaledSpace(past ? new Vector3d(c.X, c.Y, c.Z) : sun.position);
                var to = new Vector3((float)(sunAt.x - lens.x), (float)(sunAt.y - lens.y), (float)(sunAt.z - lens.z));
                if (to.sqrMagnitude < 1e-6f) return true;
                var dir = to.normalized;
                bool hidden = past ? PastLight.SunHidden : HiddenByOwnPlanet(lens, dir, lensLocal);
                var flare = SunFlare.Instance != null ? SunFlare.Instance.sunFlare : null;
                bool glare = !hidden;
                if (past) glare = PastGlare(sun, flare, lens, dir, lensLocal, hidden, glareWas);
                else if (flare != null) PlaceFlare(flare, lens, dir, forward, hidden);
                if (!hidden) TurnCoronas(sun, lens);
                return glare;
            }
            catch (System.Exception e)
            {
                End();
                if (!s_failedLogged)
                {
                    s_failedLogged = true;
                    Debug.Log($"[Kerbcast] event=sun-glare failed: {e.Message}");
                }
                return true;
            }
        }

        private static void PlaceFlare(LensFlare flare, Vector3 lens, Vector3 dir, Vector3 forward, bool hidden)
        {
            var t = flare.transform;
            var was = t.position;
            float dist = ScaledCamera.Instance != null ? Mathf.Max(1f, (was - ScaledCamera.Instance.transform.position).magnitude) : FallbackDistance;
            s_moved = t;
            s_was = was;
            s_turnWas = t.rotation;
            t.position = lens + dir * dist;
            /* A directional flare reads only which way it faces, as SunFlare.LateUpdate aims it: from the Sun toward the lens. */
            t.rotation = Quaternion.LookRotation(-dir);
            if (s_logged < LogLimit)
            {
                s_logged++;
                Debug.Log($"[Kerbcast] event=sun-glare placed flare='{flare.name}' enabled={flare.enabled} brightness={flare.brightness:G4} hiddenByPlanet={hidden} dist={dist:G4} offAxisDeg={Vector3.Angle(forward, dir):F1}");
            }
        }

        /*
         * Whether a recorded instant's render shows stock's glare: only while
         * it lands on the drawn disc, as PastGlareRules has it. Stock's aim is
         * where Unity draws its glare, from the Sun as it is now.
         */
        private static bool PastGlare(CelestialBody sun, LensFlare stock, Vector3 lens, Vector3 dir, Vector3 lensLocal, bool hidden, bool glareWas)
        {
            double offset = stock != null ? Vector3.Angle(-stock.transform.forward, dir) : double.NaN;
            var c = PastLight.SunCentre;
            double far = new DVec3(c.X - lensLocal.x, c.Y - lensLocal.y, c.Z - lensLocal.z).Magnitude;
            double disc = PastGlareRules.DiscRadiusDeg(sun.Radius, far);
            bool shows = !hidden && stock != null && PastGlareRules.Shows(glareWas, offset, disc);
            string state = hidden ? "off" : stock == null ? "none" : shows ? "stock" : "offset-off";
            if (shows != glareWas && !hidden && stock != null)
                Debug.Log($"[Kerbcast][PICTURE] event=past-glare glare={state} offsetDeg={offset:F3} discDeg={disc:F3}");
            LogPastSun(sun, lens, dir, state, offset, disc);
            return shows;
        }

        /*
         * Where each drawn part of the Sun stands from the lens of a recorded
         * instant, against where the picture places it (`dir`, from `lens` in
         * scaled space): the Sun as it is now, the Sun's mesh as this render
         * draws it, and stock's glare (`offsetDeg`, shown or not as `glare`
         * says), against the disc's angular radius.
         */
        private static void LogPastSun(CelestialBody sun, Vector3 lens, Vector3 dir, string glare, double offsetDeg, double discDeg)
        {
            float now = Time.realtimeSinceStartup;
            if (now - s_pastLoggedAt < PastLogSeconds) return;
            s_pastLoggedAt = now;
            Vector3d present = ScaledSpace.LocalToScaledSpace(sun.position);
            var toPresent = new Vector3((float)(present.x - lens.x), (float)(present.y - lens.y), (float)(present.z - lens.z));
            var mesh = sun.scaledBody != null ? sun.scaledBody.transform.position - lens : Vector3.zero;
            Debug.Log($"[Kerbcast][PICTURE] event=past-sun presentDeg={Vector3.Angle(toPresent, dir):F3} meshDeg={Vector3.Angle(mesh, dir):F3} "
                + $"glare={glare} glareDeg={offsetDeg:F3} discDeg={discDeg:F3}");
        }

        /* Stock's own turn (face the camera, then roll by the corona's spin), with the lens as the camera. */
        private static void TurnCoronas(CelestialBody sun, Vector3 lens)
        {
            var scaled = sun.scaledBody;
            if (scaled == null) return;
            scaled.GetComponentsInChildren(false, s_scratch);
            for (int i = 0; i < s_scratch.Count; i++)
            {
                var corona = s_scratch[i];
                var t = corona.transform;
                var toLens = lens - t.position;
                if (toLens.sqrMagnitude < 1e-6f) continue;
                s_turned.Add(t);
                s_turnedWas.Add(t.rotation);
                t.rotation = Quaternion.LookRotation(toLens, Vector3.up);
                t.Rotate(new Vector3(0f, 0f, corona.Rotation * corona.Speed));
            }
            s_scratch.Clear();
        }

        /* Whether the lens's own planet stands between the lens and the Sun: the ray along `dir` from `lens` enters the planet's scaled sphere. */
        private static bool HiddenByOwnPlanet(Vector3 lens, Vector3 dir, Vector3 lensLocal)
        {
            var body = FlightGlobals.getMainBody(lensLocal);
            if (body == null || body.isStar) return false;
            Vector3d centre = ScaledSpace.LocalToScaledSpace(body.position);
            double radius = body.Radius * ScaledSpace.InverseScaleFactor;
            double ox = lens.x - centre.x, oy = lens.y - centre.y, oz = lens.z - centre.z;
            double c = ox * ox + oy * oy + oz * oz - radius * radius;
            if (c <= 0) return false;
            double b = ox * dir.x + oy * dir.y + oz * dir.z;
            return b < 0 && b * b - c > 0;
        }

        /* Puts the flare and the coronas back where and as stock had them. A no-op when nothing was moved. */
        public static void End()
        {
            try
            {
                for (int i = 0; i < s_turned.Count; i++)
                    if (s_turned[i] != null) s_turned[i].rotation = s_turnedWas[i];
            }
            finally
            {
                s_turned.Clear();
                s_turnedWas.Clear();
                RestoreFlare();
            }
        }

        private static void RestoreFlare()
        {
            if (s_moved == null) return;
            try
            {
                s_moved.position = s_was;
                s_moved.rotation = s_turnWas;
            }
            finally
            {
                s_moved = null;
            }
        }
    }
}
