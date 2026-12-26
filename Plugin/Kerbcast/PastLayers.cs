using System;
using UnityEngine;

namespace Kerbcast
{
    /*
     * Ground for a camera showing a recorded instant, drawn with its craft.
     * Place shows it on `layer` for a lens at `lens`, with `origin` put at
     * `originWorld` in Unity's world and the body's axes turned to
     * `rotation`; `lens` and `origin` are metres from the body's centre in
     * its own axes (CelestialBody.GetRelSurfacePosition). It returns null, or
     * why there is no ground. Ready answers the same and shows nothing, so a
     * frame can be given up before any of it is drawn. Hide takes the ground
     * out of every camera's sight.
     */
    internal interface IPastGround
    {
        string Ready(CelestialBody body, Vector3d lens);
        string Place(CelestialBody body, Vector3d lens, Vector3d origin, Vector3 originWorld, Quaternion rotation, int layer);
        void Hide();
        /* Metres from `lens` down to the ground; NaN for no ground, infinity when well above all of it. */
        double HeightOver(CelestialBody body, Vector3d lens);
    }

    /*
     * The near and far layers of a frame that shows a recorded instant, drawn
     * apart from the live scene. Two cameras and one Sun of its own see one
     * spare layer (SystemLights.Spares) and nothing else does, so no live
     * craft, building, terrain, particle or light can reach the frame. The
     * lens is Unity's origin and everything is placed from it, so places keep
     * their precision however far the lens is from the scene's own origin.
     *
     * The cameras copy the live ones' optics each frame but none of what
     * hangs on them: no effect's or mod's component or command buffer comes
     * along, except a mod that only works on the finished image
     * (ICameraModIntegration.FinishedImageOnly).
     *
     * Begin and End pair up round one camera's local layers, End in a
     * finally. The scaled layer borrows spare layers for its own lights, but
     * has given them back before this begins.
     */
    internal sealed class PastLayers : IDisposable
    {
        private const string Tag = "[Kerbcast][PICTURE]";
        private static readonly int FxDirectionId = Shader.PropertyToID("_LightDirection0");
        private static readonly int FxDepthId = Shader.PropertyToID("_FXDepthMap");
        private static readonly float[] s_noCullDistances = new float[32];
        private static readonly int[] s_spares = new int[32];
        private static bool s_noLayerLogged;
        private static Light s_sun;

        /* The shadow settings a render reads, written only where they differ from the ones in force. */
        private struct ShadowSet
        {
            private float _distance, _split2;
            private Vector3 _split4;
            private int _cascades;
            private ShadowProjection _projection;

            public static ShadowSet InForce() => new ShadowSet
            {
                _distance = QualitySettings.shadowDistance, _cascades = QualitySettings.shadowCascades,
                _split2 = QualitySettings.shadowCascade2Split, _split4 = QualitySettings.shadowCascade4Split,
                _projection = QualitySettings.shadowProjection,
            };

            public void Apply()
            {
                var now = InForce();
                if (!now._projection.Equals(_projection)) QualitySettings.shadowProjection = _projection;
                if (now._distance != _distance) QualitySettings.shadowDistance = _distance;
                if (now._cascades != _cascades) QualitySettings.shadowCascades = _cascades;
                if (now._split2 != _split2) QualitySettings.shadowCascade2Split = _split2;
                if (!now._split4.Equals(_split4)) QualitySettings.shadowCascade4Split = _split4;
            }
        }

        /* Stock's flight settings, as it applied them at quality level s_flightLevel. */
        private static ShadowSet s_flight;
        private static int s_flightLevel = -1;

        private readonly uint _id;
        private readonly Held<Light, int> _lights = new Held<Light, int>((l, mask) => { if (l != null) l.cullingMask = mask; });
        private readonly Held<Projector, int> _projectors = new Held<Projector, int>((p, mask) => { if (p != null) p.ignoreLayers = mask; });
        private Camera _near, _far;
        private IntegrationHost _host;

        private bool _held;
        private Vector4 _fxDirection;
        private Texture _fxDepth;
        private readonly PastHaze _haze;
        private ShadowSet _shadows;

        public PastLayers(uint id)
        {
            _id = id;
            _haze = new PastHaze($"Kerbcast_{id}");
        }

        /* The layer the next frame draws on, or -1 while everything KSP leaves unnamed is in use. */
        public int Layer { get; private set; } = -1;

        /* Picks the layer. False when there is none, and nothing can be drawn apart from the scene. */
        public bool PickLayer()
        {
            int n = SystemLights.Spares(s_spares);
            Layer = n > 0 ? s_spares[n - 1] : -1;
            if (Layer < 0 && !s_noLayerLogged) Debug.LogWarning($"{Tag} event=past-layer none free: recorded instants are sent black");
            s_noLayerLogged = Layer < 0;
            return Layer >= 0;
        }

        /*
         * Readies the cameras, at the origin and looking along `look`, and the
         * light, for a lens `altitudeM` above `body`, with its haze when
         * `ground` is drawn. `far` may be null.
         */
        public void Begin(Camera near, Camera far, Quaternion look, CelestialBody body, double altitudeM, bool ground, IntegrationHost host)
        {
            End();
            Ready(ref _near, near, look, "PastNear", host);
            Ready(ref _far, far, look, "PastFar", null);

            _held = true;
            _fxDirection = Shader.GetGlobalVector(FxDirectionId);
            _fxDepth = Shader.GetGlobalTexture(FxDepthId);
            _shadows = ShadowSet.InForce();

            /* The plasma's inputs are the active craft's. Nothing drawn here reads them, and this keeps it so for a part shader that would. */
            Shader.SetGlobalVector(FxDirectionId, Vector4.zero);
            Shader.SetGlobalTexture(FxDepthId, Texture2D.whiteTexture);
            _haze.Begin(body, altitudeM);
            /* Stock moves the cascades with the main camera's zoom and sets the distance by scene; these are its flight values with neither. */
            HoldFlightShadows();
            KeepOthersOut(1 << Layer);
            LightLayer();
            _haze.Light(s_sun, ground);
        }

        public void RenderFar()
        {
            if (_far == null) return;
            _haze.Reach(_far);
            _far.Render();
        }

        public void RenderNear()
        {
            if (_near == null) return;
            _haze.Reach(_near);
            _near.Render();
        }

        /* Puts back everything Begin changed, however far it got. */
        public void End()
        {
            if (!_held) return;
            _held = false;
            try
            {
                if (s_sun != null) s_sun.enabled = false;
                try { _lights.Restore(); }
                finally { _projectors.Restore(); }
            }
            finally
            {
                try
                {
                    Shader.SetGlobalVector(FxDirectionId, _fxDirection);
                    Shader.SetGlobalTexture(FxDepthId, _fxDepth);
                    _fxDepth = null;
                    _haze.End();
                }
                finally
                {
                    _shadows.Apply();
                }
            }
        }

        public void Dispose()
        {
            End();
            if (_near != null)
            {
                _host?.RemoveFromLayer(_near, CameraLayers.Near);
                UnityEngine.Object.Destroy(_near.gameObject);
            }
            if (_far != null) UnityEngine.Object.Destroy(_far.gameObject);
            _near = _far = null;
            _host = null;
        }

        private void Ready(ref Camera cam, Camera live, Quaternion look, string name, IntegrationHost host)
        {
            if (live == null) return;
            bool made = cam == null;
            if (made)
            {
                var go = new GameObject($"Kerbcast_{_id}_{name}");
                cam = go.AddComponent<Camera>();
                cam.enabled = false;
                go.AddComponent<CanvasHack>();
            }
            cam.CopyFrom(live);
            cam.enabled = false;
            cam.cullingMask = 1 << Layer;
            /* The live copy may be set to a deferred path that needs its own mod's component. */
            cam.renderingPath = RenderingPath.Forward;
            cam.depthTextureMode = DepthTextureMode.None;
            cam.useOcclusionCulling = false;
            cam.layerCullDistances = s_noCullDistances;
            cam.transform.SetPositionAndRotation(Vector3.zero, look);
            if (!made || host == null) return;
            _host = host;
            host.ApplyFinishedImage(cam, CameraLayers.Near);
        }

        /* Stock's own choice for a quality level is taken once, by letting it apply it, and compared after that. */
        private static void HoldFlightShadows()
        {
            int level = QualitySettings.GetQualityLevel();
            if (level == s_flightLevel)
            {
                s_flight.Apply();
                return;
            }
            var stock = DynamicShadowSettings.Instance;
            if (stock == null || stock.Flight == null) return;
            stock.ApplyShadowSettings(stock.Flight);
            s_flight = ShadowSet.InForce();
            s_flightLevel = level;
        }

        /* Every light and projector that would reach the layer is kept off it: they are the present's, however they are masked. */
        private void KeepOthersOut(int layer)
        {
            var lights = SystemLights.SceneLights();
            for (int i = 0; i < lights.Length; i++)
            {
                var l = lights[i];
                /* One switched off lights nothing, and a stand-in's lamp is the past's own. */
                if (l == null || l == s_sun || !l.enabled || PastLamps.Owns(l)) continue;
                int mask = l.cullingMask;
                _lights.Hold(l, mask, mask & ~layer);
            }
            var projectors = SystemLights.SceneProjectors();
            for (int i = 0; i < projectors.Length; i++)
            {
                var p = projectors[i];
                if (p == null || !p.enabled) continue;
                int ignored = p.ignoreLayers;
                _projectors.Hold(p, ignored, ignored | layer);
            }
        }

        /* The Sun as PastLight holds it, in a light of its own: mods hang shadow buffers and cloud cookies on the live one. */
        private void LightLayer()
        {
            if (s_sun == null)
            {
                var go = new GameObject("Kerbcast past sun");
                UnityEngine.Object.DontDestroyOnLoad(go);
                s_sun = go.AddComponent<Light>();
                s_sun.enabled = false;
                s_sun.type = LightType.Directional;
            }
            s_sun.cullingMask = 1 << Layer;
            s_sun.enabled = PastLight.Shape(s_sun);
        }
    }
}
