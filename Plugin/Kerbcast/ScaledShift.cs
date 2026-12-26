using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Kerbcast
{
    /*
     * Scaled space drawn about a recorded lens, for one camera's scaled render.
     * Stock keeps scaled space centred near the main camera, and a float a
     * hundred million km from there is good to no better than kilometres. This
     * makes the lens the centre instead: ScaledSpace's own offset is swapped
     * for the lens's, so whatever turns a world place into a scaled one
     * during the render, stock's code or a mod's, lands in the same space, and
     * every body is placed again through it, in doubles until the last step.
     *
     * Children of a body's scaled object (atmosphere shell, coronas, rings,
     * cloud layers, a mod's sky) move with it. Shader inputs that hold a
     * scaled place written earlier in the frame do not, so Follow writes those
     * again. Scatterer's eclipse shadows hold the places of several bodies in
     * inputs that cannot be read back, so they are switched off for the render
     * rather than cast from the wrong place.
     *
     * Begin and End pair up round one render, End in a finally. End puts back
     * the values Begin and Follow found.
     */
    internal sealed class ScaledShift
    {
        private const string Tag = "[Kerbcast][PICTURE]";
        private const float ScanSeconds = 30f;
        private const string EclipsesOn = "ECLIPSES_ON", EclipsesOff = "ECLIPSES_OFF";
        private static readonly int ShellCentreId = Shader.PropertyToID("_OffsetTransform");
        private static readonly int CameraPosId = Shader.PropertyToID("_v4CameraPos");
        private static readonly int CameraHeightId = Shader.PropertyToID("_fCameraHeight");
        private static readonly int CameraHeight2Id = Shader.PropertyToID("_fCameraHeight2");
        private static readonly int UnderwaterId = Shader.PropertyToID("_fCamHeightUnderwater");
        private static readonly int PlanetOriginId = Shader.PropertyToID("_PlanetOrigin");

        private static FieldInfo s_offset;
        private static bool s_looked;

        /* A shell's centre, and the camera as it sees it: AtmosphereFromGround writes both once a frame, for the main camera. */
        private struct ShellView : IEquatable<ShellView>
        {
            public Vector4 Centre, Camera;
            public float Height, Height2, Underwater;

            public bool Equals(ShellView o) =>
                Centre.Equals(o.Centre) && Camera.Equals(o.Camera) && Height.Equals(o.Height) && Height2.Equals(o.Height2) && Underwater.Equals(o.Underwater);
        }

        /* A material drawn on a body that holds a scaled place or an eclipse. */
        private struct Input
        {
            public Renderer On;
            public Material Material;
            public bool Origin;
        }

        private static readonly Dictionary<CelestialBody, List<Input>> s_inputs = new Dictionary<CelestialBody, List<Input>>();
        private static readonly List<Renderer> s_scratch = new List<Renderer>();
        private static readonly List<Material> s_materials = new List<Material>();
        private static float s_scannedAt;
        private static GameScenes s_scannedScene;

        private readonly MaterialPropertyBlock _block = new MaterialPropertyBlock();
        private readonly Held<Transform, Vector3> _places = new Held<Transform, Vector3>((t, v) => { if (t != null) t.localPosition = v; });
        private readonly Held<Renderer, ShellView> _shells;
        private readonly Held<Material, Vector4> _origins = new Held<Material, Vector4>((m, v) => { if (m != null) m.SetVector(PlanetOriginId, v); });
        private readonly Held<Material, bool> _eclipses = new Held<Material, bool>(SetEclipses);
        private bool _held;
        private object _offsetWas;

        public ScaledShift()
        {
            _shells = new Held<Renderer, ShellView>(SetShell);
        }

        /*
         * Centres scaled space on `lens`, a world place, and moves every body
         * there. False, changing nothing, when this game's ScaledSpace is not
         * the one known: the picture is then drawn in stock's space, as right
         * as its floats allow.
         */
        public bool Begin(DVec3 lens, List<CelestialBody> bodies)
        {
            End();
            var offset = Offset();
            if (offset == null) return false;
            _offsetWas = offset.GetValue(null);
            _held = true;
            var o = PastLens.ScaledOffset(lens, ScaledSpace.InverseScaleFactor);
            offset.SetValue(null, new Vector3d(o.X, o.Y, o.Z));
            var at = ScaledSpace.LocalToScaledSpace(new Vector3d(lens.X, lens.Y, lens.Z));
            if (!(at.magnitude < 1e-3))
            {
                End();
                s_offset = null;
                Debug.LogWarning($"{Tag} event=scaled-shift unavailable: scaled space did not follow its offset");
                return false;
            }
            for (int i = 0; i < bodies.Count; i++)
            {
                var b = bodies[i];
                var t = b != null && b.scaledBody != null ? b.scaledBody.transform : null;
                if (t == null) continue;
                _places.Keep(t, t.localPosition);
                t.position = ScaledSpace.LocalToScaledSpace(b.position);
            }
            Scan(bodies);
            return true;
        }

        /* Once `body` stands where the picture draws it, `centre` in the world: gives its shell this lens's view, and its mods' materials its place. */
        public void Follow(CelestialBody body, DVec3 centre, DVec3 lens)
        {
            var shell = body.afg != null ? body.afg.GetComponent<Renderer>() : null;
            if (shell != null) FollowShell(body.afg, shell, lens - centre, lens);
            if (!_held || !s_inputs.TryGetValue(body, out var inputs)) return;
            for (int i = 0; i < inputs.Count; i++)
            {
                var m = inputs[i].Material;
                var r = inputs[i].On;
                /* A cloud layer moves to the ground's own scene and back as its body's terrain comes and goes. */
                if (m == null || r == null || !r.transform.IsChildOf(body.scaledBody.transform)) continue;
                if (inputs[i].Origin)
                {
                    var was = m.GetVector(PlanetOriginId);
                    var p = r.transform.position;
                    _origins.Hold(m, was, new Vector4(p.x, p.y, p.z, was.w));
                }
                if (m.IsKeywordEnabled(EclipsesOn)) _eclipses.Hold(m, true, false);
            }
        }

        public void End()
        {
            try { _eclipses.Restore(); }
            finally
            {
                try { _origins.Restore(); }
                finally
                {
                    try { _shells.Restore(); }
                    finally
                    {
                        try { _places.Restore(); }
                        finally
                        {
                            if (_held && s_offset != null) s_offset.SetValue(null, _offsetWas);
                            _held = false;
                        }
                    }
                }
            }
        }

        private void FollowShell(AtmosphereFromGround afg, Renderer r, DVec3 centreToLens, DVec3 lens)
        {
            r.GetPropertyBlock(_block);
            var was = new ShellView
            {
                Centre = _block.GetVector(ShellCentreId), Camera = _block.GetVector(CameraPosId), Height = _block.GetFloat(CameraHeightId),
                Height2 = _block.GetFloat(CameraHeight2Id), Underwater = _block.GetFloat(UnderwaterId),
            };
            Vector3 eye = ScaledSpace.LocalToScaledSpace(new Vector3d(lens.X, lens.Y, lens.Z));
            double k = ScaledSpace.ScaleFactor;
            float height = (float)(centreToLens.Magnitude / k);
            double depth = CommandCameraMath.LensDepthM(centreToLens.Magnitude, afg.pRadius, k);
            _shells.Hold(r, was, new ShellView
            {
                Centre = afg.transform.position, Camera = new Vector4(eye.x, eye.y, eye.z, 0f), Height = height, Height2 = height * height,
                Underwater = depth >= 0 ? Mathf.Min((float)depth * afg.oceanDepthRecip, 1f) : 0f,
            });
        }

        private void SetShell(Renderer r, ShellView v)
        {
            if (r == null) return;
            r.GetPropertyBlock(_block);
            _block.SetVector(ShellCentreId, v.Centre);
            _block.SetVector(CameraPosId, v.Camera);
            _block.SetFloat(CameraHeightId, v.Height);
            _block.SetFloat(CameraHeight2Id, v.Height2);
            _block.SetFloat(UnderwaterId, v.Underwater);
            r.SetPropertyBlock(_block);
        }

        private static void SetEclipses(Material m, bool on)
        {
            if (m == null) return;
            m.DisableKeyword(on ? EclipsesOff : EclipsesOn);
            m.EnableKeyword(on ? EclipsesOn : EclipsesOff);
        }

        /* Finds the materials Follow writes to, again on a scene change and every ScanSeconds, as mods rebuild theirs. */
        private static void Scan(List<CelestialBody> bodies)
        {
            if (s_scannedScene == HighLogic.LoadedScene && s_inputs.Count > 0 && Time.realtimeSinceStartup - s_scannedAt < ScanSeconds) return;
            s_scannedScene = HighLogic.LoadedScene;
            s_scannedAt = Time.realtimeSinceStartup;
            s_inputs.Clear();
            for (int i = 0; i < bodies.Count; i++)
            {
                var b = bodies[i];
                if (b == null || b.scaledBody == null) continue;
                var found = new List<Input>();
                b.scaledBody.GetComponentsInChildren(true, s_scratch);
                for (int r = 0; r < s_scratch.Count; r++)
                {
                    s_scratch[r].GetSharedMaterials(s_materials);
                    for (int m = 0; m < s_materials.Count; m++)
                    {
                        var material = s_materials[m];
                        if (material == null) continue;
                        bool origin = material.HasProperty(PlanetOriginId);
                        if (origin || material.IsKeywordEnabled(EclipsesOn)) found.Add(new Input { On = s_scratch[r], Material = material, Origin = origin });
                    }
                }
                s_inputs[b] = found;
            }
            s_scratch.Clear();
            s_materials.Clear();
        }

        private static FieldInfo Offset()
        {
            if (s_looked) return s_offset;
            s_looked = true;
            var field = typeof(ScaledSpace).GetField("totalOffset", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            if (field != null && field.FieldType == typeof(Vector3d)) s_offset = field;
            if (s_offset == null) Debug.LogWarning($"{Tag} event=scaled-shift unavailable: recorded instants are drawn in stock's scaled space");
            return s_offset;
        }
    }
}
