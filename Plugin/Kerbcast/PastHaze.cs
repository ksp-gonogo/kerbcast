using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Kerbcast
{
    /*
     * Stock's height haze for one recorded instant's local layers. Stock's
     * terrain shaders fade the ground toward a fog colour by its depth from
     * the camera, with globals PQSMod_AerialPerspectiveMaterial sets for the
     * main camera over the active body; these are set instead for the past
     * lens over its own body, at any height, as stock sets them. The ground
     * drawn for the past (PastGround) has a shader that does not read them,
     * so the same haze is laid on it with Unity's linear fog, in the colour
     * the body's terrain material fades to, lit as the terrain would light it.
     * A lens under the sea has the sea's fog in place of the haze (Water).
     *
     * Begin and End pair up, End in a finally, with Light once the Sun is
     * shaped and Reach before each camera renders.
     */
    internal sealed class PastHaze
    {
        private const string Tag = "[Kerbcast][PICTURE]";
        private static readonly int AltitudeId = Shader.PropertyToID("_cameraAltitude");
        private static readonly int DensityId = Shader.PropertyToID("_heightDensityAtViewer");
        private static readonly int GlobalDensityId = Shader.PropertyToID("_globalDensity");
        private static readonly int FallOffId = Shader.PropertyToID("_heightFallOff");
        private static readonly int DepthId = Shader.PropertyToID("_atmosphereDepth");
        private static readonly int RampId = Shader.PropertyToID("_fogColorRamp");
        private static readonly int FlatId = Shader.PropertyToID("_fogColor");
        /* Where stock's terrain shaders read their fog ramp, across which they go by the Sun's direction against the ground's. */
        private const double RampV = 0.75;
        /* A ramp bigger than this is no ramp, and is not read back. */
        private const int MaxRampTexels = 1 << 16;
        private static readonly Dictionary<PQS, KnownMod> s_mods = new Dictionary<PQS, KnownMod>();
        /* How long a body found with no haze mod goes before it is looked at again, in case one is turned on. */
        private const float LookAgainS = 10f;
        private static readonly Dictionary<CelestialBody, Tint> s_tints = new Dictionary<CelestialBody, Tint>();
        private static readonly Dictionary<Texture, Ramp> s_ramps = new Dictionary<Texture, Ramp>();
        private static bool s_looked;
        private static string s_skyMod;

        private sealed class Ramp
        {
            public float[] Rgb;
            public int Width, Height;
            public RampWrap U, V;
        }

        private struct KnownMod
        {
            public PQSMod_AerialPerspectiveMaterial Mod;
            public float LookAgainAt;
        }

        /* What a body's terrain fades to, as read from the material it was read from, and whether it had a haze mod then. */
        private sealed class Tint
        {
            public Material From;
            public bool HadMod;
            public Ramp Ramp;
            public Color? Flat;
            /* stock-ramp, stock-colour or none. */
            public string Kind;
            public string Why;
        }

        private struct FogState
        {
            private bool _on;
            private FogMode _mode;
            private Color _colour;
            private float _start, _end, _density;

            public static FogState Now() => new FogState
            {
                _on = RenderSettings.fog, _mode = RenderSettings.fogMode, _colour = RenderSettings.fogColor,
                _start = RenderSettings.fogStartDistance, _end = RenderSettings.fogEndDistance, _density = RenderSettings.fogDensity,
            };

            public bool On => _on;

            public void Apply()
            {
                RenderSettings.fogMode = _mode;
                RenderSettings.fogColor = _colour;
                RenderSettings.fogStartDistance = _start;
                RenderSettings.fogEndDistance = _end;
                RenderSettings.fogDensity = _density;
                RenderSettings.fog = _on;
            }
        }

        private readonly string _view;
        private bool _held, _airHeld, _fogHeld, _lit;
        private float _altitude, _density, _globalDensity, _fallOff, _depth;
        private FogState _fog;
        private CelestialBody _body;
        private double _altitudeM, _perMetre, _endM;
        /* What the last line logged was about, to log again only on a change. */
        private string _loggedState;
        private CelestialBody _loggedBody;
        private double _loggedBand = double.NaN;

        /* `view` tells this camera's log lines from another's. */
        public PastHaze(string view)
        {
            _view = view;
        }

        /* Whether an instant inside an atmosphere may be drawn: not under a mod that draws its own sky, unless the debug setting says so. */
        public static bool AirDrawn
        {
            get
            {
                if (!s_looked)
                {
                    s_looked = true;
                    s_skyMod = PastAir.SkyMod(AssemblyLoader.loadedAssemblies.Select(a => a.name));
                    if (s_skyMod != null)
                        Debug.Log($"{Tag} event=past-air mod={s_skyMod} drawn={KerbcastSettings.DebugPastInAirWithScattererOrEve}");
                }
                return s_skyMod == null || KerbcastSettings.DebugPastInAirWithScattererOrEve;
            }
        }

        private static bool OpenGl
        {
            get
            {
                var api = SystemInfo.graphicsDeviceType;
                return !SystemInfo.usesReversedZBuffer
                    && (api == GraphicsDeviceType.OpenGLCore || api == GraphicsDeviceType.OpenGLES2 || api == GraphicsDeviceType.OpenGLES3);
            }
        }

        public void Begin(CelestialBody body, double altitudeM)
        {
            End();
            _altitude = Shader.GetGlobalFloat(AltitudeId);
            _density = Shader.GetGlobalFloat(DensityId);
            _held = true;
            _fog = FogState.Now();
            _fogHeld = true;
            if (_fog.On) RenderSettings.fog = false;
            _body = body;
            _altitudeM = altitudeM;
            _perMetre = 0;
            float altitude = 0f, density = 0f;
            var mod = ModOf(body.pqsController);
            if (mod != null && AerialFog.TryAt(body.Radius + altitudeM, body.Radius, mod.atmosphereDepth, mod.heightFalloff, out var a, out var d))
            {
                altitude = a;
                density = d;
                _perMetre = -(double)mod.globalDensity * d;
                _globalDensity = Shader.GetGlobalFloat(GlobalDensityId);
                _fallOff = Shader.GetGlobalFloat(FallOffId);
                _depth = Shader.GetGlobalFloat(DepthId);
                _airHeld = true;
                Shader.SetGlobalFloat(GlobalDensityId, mod.globalDensity);
                Shader.SetGlobalFloat(FallOffId, mod.heightFalloff);
                Shader.SetGlobalFloat(DepthId, mod.atmosphereDepth);
            }
            Shader.SetGlobalFloat(AltitudeId, altitude);
            Shader.SetGlobalFloat(DensityId, density);
        }

        /*
         * Lays the haze on the ground, when `ground` is drawn, lit by `sun`
         * (null or off for none) at PastLight.SunUp and by the ambient light
         * in force. Call once the light is shaped.
         */
        public void Light(Light sun, bool ground)
        {
            _lit = false;
            if (!_held) return;
            if (WaterFog.Under(_body.ocean, _altitudeM))
            {
                Water(sun);
                return;
            }
            var tint = ground && _perMetre > 0 ? TintOf(_body) : null;
            if (tint == null || tint.Kind == "none" || !AerialFog.LinearEnd(_perMetre, _altitudeM, _body.Radius, out _endM))
            {
                Note(ground ? "none" : "no-ground", default);
                return;
            }
            double sunUp = PastLight.SunUp;
            var ramp = tint.Ramp != null
                ? AerialFog.Sample(tint.Ramp.Rgb, tint.Ramp.Width, tint.Ramp.Height, double.IsNaN(sunUp) ? 0 : -sunUp, RampV, tint.Ramp.U, tint.Ramp.V)
                : Rgb(tint.Flat ?? Color.black);
            var c = sun != null && sun.enabled ? sun.color * sun.intensity : Color.black;
            var lit = AerialFog.Lit(ramp, Rgb(c), sunUp, Rgb(RenderSettings.ambientLight));
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = new Color((float)lit.R, (float)lit.G, (float)lit.B, 1f);
            _lit = true;
            Note("on", lit);
        }

        /*
         * Under the sea, the sea's fog in place of the air's haze, on the
         * craft as well as the ground: stock's part shaders fade toward the
         * body's underwater fog colour by distance (WaterFog), and here
         * Unity's fog does it for everything on the layer, in that colour lit
         * as the haze's is. The part shaders' own fade stays off
         * (PastLight), so nothing is fogged twice.
         */
        private void Water(Light sun)
        {
            if (!WaterFog.LinearEnd(_body.oceanAlbedoDistanceScalar, _body.oceanMaxAlbedoFog, out _endM))
            {
                Note("water-none", default);
                return;
            }
            var c = sun != null && sun.enabled ? sun.color * sun.intensity : Color.black;
            var lit = AerialFog.Lit(Rgb(_body.oceanFogColorStart), Rgb(c), PastLight.SunUp, Rgb(RenderSettings.ambientLight));
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = new Color((float)lit.R, (float)lit.G, (float)lit.B, 1f);
            _lit = true;
            Note("water", lit);
        }

        /* Sets the haze's reach for `camera`'s clip planes, just before it renders. */
        public void Reach(Camera camera)
        {
            if (!_lit || camera == null) return;
            bool on = AerialFog.ClipFog(0, _endM, camera.nearClipPlane, camera.farClipPlane, OpenGl, out float start, out float end);
            if (on)
            {
                RenderSettings.fogStartDistance = start;
                RenderSettings.fogEndDistance = end;
            }
            RenderSettings.fog = on;
        }

        public void End()
        {
            _lit = false;
            if (!_held) return;
            _held = false;
            _body = null;
            try
            {
                Shader.SetGlobalFloat(AltitudeId, _altitude);
                Shader.SetGlobalFloat(DensityId, _density);
                if (_airHeld)
                {
                    _airHeld = false;
                    Shader.SetGlobalFloat(GlobalDensityId, _globalDensity);
                    Shader.SetGlobalFloat(FallOffId, _fallOff);
                    Shader.SetGlobalFloat(DepthId, _depth);
                }
            }
            finally
            {
                if (_fogHeld) _fog.Apply();
                _fogHeld = false;
            }
        }

        /*
         * What the haze on `body` is taken from, for the log: haze=stock-ramp
         * or stock-colour with the sphere's own values, or haze=none and why.
         */
        public static string Describe(CelestialBody body)
        {
            var tint = TintOf(body);
            var mod = ModOf(body != null ? body.pqsController : null);
            string fades = Fades(body);
            if (tint.Kind == "none") return $"haze=none hazeWhy=\"{tint.Why}\" {fades}";
            if (mod == null) return $"haze=none hazeWhy=\"no aerial perspective\" {fades}";
            string values = $"haze={tint.Kind} globalDensity={mod.globalDensity:G4} heightFalloff={mod.heightFalloff:G4} atmosphereDepth={mod.atmosphereDepth:G6}";
            if (tint.Ramp == null) return $"{values} fogColour={Show(Rgb(tint.Flat ?? Color.black))} {fades}";
            var r = tint.Ramp;
            return $"{values} ramp={r.Width}x{r.Height} wrap={r.U}/{r.V} rampNoon={Show(AerialFog.Sample(r.Rgb, r.Width, r.Height, -1, RampV, r.U, r.V))} "
                + $"rampDusk={Show(AerialFog.Sample(r.Rgb, r.Width, r.Height, 0, RampV, r.U, r.V))} {fades}";
        }

        /*
         * How stock hands a body's look over from its terrain to its scaled
         * sphere with height, for the log: the terrain material's shader and
         * queue, the altitudes and values of the terrain's own fade
         * (PQSMod_CelestialBodyTransform.planetFade), and the scaled sphere's
         * (ScaledSpaceFader).
         */
        private static string Fades(CelestialBody body)
        {
            try
            {
                var pqs = body != null ? body.pqsController : null;
                var material = pqs != null ? pqs.surfaceMaterial : null;
                string terrain = material != null
                    ? $"terrainShader=\"{(material.shader != null ? material.shader.name : "none")}\" terrainQueue={material.renderQueue} terrainType={material.GetTag("RenderType", true, "none")}"
                    : "terrainShader=none";
                var link = pqs != null ? pqs.GetComponentInChildren<PQSMod_CelestialBodyTransform>(true) : null;
                var fade = link != null ? link.planetFade : null;
                string planet = fade == null ? "planetFade=none"
                    : $"planetFade={fade.fadeFloatName}@{fade.fadeStart:F0}-{fade.fadeEnd:F0}:{fade.valueStart:G3}->{fade.valueEnd:G3}"
                        + (fade.highQualityShaderFadeStart > 0f ? $" planetFadeHigh={fade.highQualityShaderFadeStart:F0}-{fade.highQualityShaderFadeEnd:F0}" : "")
                        + (material != null && !string.IsNullOrEmpty(fade.fadeFloatName) && material.HasProperty(fade.fadeFloatName)
                            ? $" planetFadeNow={material.GetFloat(fade.fadeFloatName):G3}" : "");
                var fader = body != null && body.scaledBody != null ? body.scaledBody.GetComponent<ScaledSpaceFader>() : null;
                string scaled = fader == null ? "scaledFade=none" : $"scaledFade={fader.floatName}@{fader.fadeStart:F0}-{fader.fadeEnd:F0}"
                    + (fader.highQualityShaderFadeStart > 0f ? $" scaledFadeHigh={fader.highQualityShaderFadeStart:F0}-{fader.highQualityShaderFadeEnd:F0}" : "");
                return $"{terrain} {planet} {scaled} stockTerrainTo={StockTerrainTo(body):F0} shaderQuality={GameSettings.TERRAIN_SHADER_QUALITY}";
            }
            catch (Exception ex)
            {
                return $"fades=unread why=\"{PastGroundMath.Thrown(ex)}\"";
            }
        }

        private static readonly Dictionary<PQS, PQSMod_CelestialBodyTransform> s_links = new Dictionary<PQS, PQSMod_CelestialBodyTransform>();
        private const string PlanetOpacity = "_PlanetOpacity";

        /* The altitude above which stock switches `body`'s terrain off, unbounded for a body it never switches by altitude. */
        public static double StockTerrainTo(CelestialBody body)
        {
            var link = LinkOf(body);
            /* The space centre's hold on its body's sphere is left out: it is so only for the live scene. */
            if (link == null) return double.PositiveInfinity;
            return FarTerrain.StockTerrainTo(link.deactivateAltitude, link.highQualityShaderDeactivateAltitude, GameSettings.TERRAIN_SHADER_QUALITY);
        }

        /*
         * What stock's planet fade (PQSMod_CelestialBodyTransform.planetFade)
         * sets on `body`'s terrain material for an eye `altitudeM` up, and the
         * property it sets. False when the body has no such fade.
         */
        public static bool TerrainFadeAt(CelestialBody body, double altitudeM, out string property, out float value)
        {
            var link = LinkOf(body);
            var fade = link != null ? link.planetFade : null;
            property = fade != null ? fade.fadeFloatName : null;
            value = 0f;
            if (string.IsNullOrEmpty(property)) return false;
            value = (float)AerialFog.PlanetFade(altitudeM, fade.fadeStart, fade.fadeEnd, fade.valueStart, fade.valueEnd,
                fade.highQualityShaderFadeStart, fade.highQualityShaderFadeEnd, GameSettings.TERRAIN_SHADER_QUALITY);
            return true;
        }

        /*
         * The altitude up to which any of `body`'s terrain shows: where its
         * planet fade ends at the shader quality in force, the terrain then
         * wholly faded into the sphere behind it, else where stock switches the
         * terrain off (StockTerrainTo).
         */
        public static double TerrainSeenTo(CelestialBody body)
        {
            var link = LinkOf(body);
            var fade = link != null ? link.planetFade : null;
            if (fade == null || string.IsNullOrEmpty(fade.fadeFloatName)) return StockTerrainTo(body);
            return fade.highQualityShaderFadeEnd > 0f && GameSettings.TERRAIN_SHADER_QUALITY >= 2 ? fade.highQualityShaderFadeEnd : fade.fadeEnd;
        }

        private static PQSMod_CelestialBodyTransform LinkOf(CelestialBody body)
        {
            var pqs = body != null ? body.pqsController : null;
            if (pqs == null) return null;
            /* A sphere without one is remembered as null; one destroyed since is looked up again. */
            if (!s_links.TryGetValue(pqs, out var link) || (!ReferenceEquals(link, null) && link == null))
                s_links[pqs] = link = pqs.GetComponentInChildren<PQSMod_CelestialBodyTransform>(true);
            return link;
        }

        private static PQSMod_AerialPerspectiveMaterial ModOf(PQS pqs)
        {
            if (pqs == null) return null;
            float now = Time.realtimeSinceStartup;
            if (s_mods.TryGetValue(pqs, out var known))
            {
                if (known.Mod != null && known.Mod.modEnabled) return known.Mod;
                if (ReferenceEquals(known.Mod, null) && now < known.LookAgainAt) return null;
            }
            PQSMod_AerialPerspectiveMaterial mod = null;
            foreach (var m in pqs.GetComponentsInChildren<PQSMod_AerialPerspectiveMaterial>(true))
                if (m.modEnabled)
                {
                    mod = m;
                    break;
                }
            s_mods[pqs] = new KnownMod { Mod = mod, LookAgainAt = now + LookAgainS };
            return mod;
        }

        /* Read once for each material a body's terrain is drawn with: a new terrain detail setting gives it a new one. */
        private static Tint TintOf(CelestialBody body)
        {
            var pqs = body != null ? body.pqsController : null;
            var material = pqs != null ? pqs.surfaceMaterial : null;
            bool hasMod = ModOf(pqs) != null;
            if (body != null && s_tints.TryGetValue(body, out var known) && ReferenceEquals(known.From, material) && known.HadMod == hasMod) return known;
            var tint = new Tint { From = material, HadMod = hasMod, Kind = "none" };
            try
            {
                if (!hasMod) tint.Why = "no aerial perspective";
                else if (material == null) tint.Why = "no terrain material";
                else if (material.IsKeywordEnabled("AERIAL_OFF")) tint.Why = "terrain drawn without it";
                else if (material.HasProperty(RampId) && material.GetTexture(RampId) != null)
                {
                    tint.Ramp = Read(material.GetTexture(RampId));
                    tint.Kind = tint.Ramp != null ? "stock-ramp" : "none";
                    tint.Why = tint.Ramp != null ? null : "fog ramp could not be read";
                }
                else if (material.HasProperty(FlatId))
                {
                    tint.Flat = material.GetColor(FlatId);
                    tint.Kind = "stock-colour";
                }
                else tint.Why = $"terrain drawn with {(material.shader != null ? material.shader.name : "nothing")}, which has no fog colour";
            }
            catch (Exception ex)
            {
                tint = new Tint { From = material, HadMod = hasMod, Kind = "none", Why = $"reading it threw {PastGroundMath.Thrown(ex)}" };
            }
            if (body != null) s_tints[body] = tint;
            return tint;
        }

        /* A ramp's texels, read back from the GPU unless they are kept in memory. Null when it is too big or cannot be read. */
        private static Ramp Read(Texture texture)
        {
            if (s_ramps.TryGetValue(texture, out var ramp)) return ramp;
            int w = texture.width, h = texture.height;
            if (w <= 0 || h <= 0 || w * h > MaxRampTexels) return null;
            Color[] pixels;
            if (texture is Texture2D kept && kept.isReadable) pixels = kept.GetPixels();
            else
            {
                var target = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                var active = RenderTexture.active;
                Texture2D copy = null;
                try
                {
                    Graphics.Blit(texture, target);
                    RenderTexture.active = target;
                    copy = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
                    copy.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    pixels = copy.GetPixels();
                }
                finally
                {
                    RenderTexture.active = active;
                    RenderTexture.ReleaseTemporary(target);
                    if (copy != null) UnityEngine.Object.Destroy(copy);
                }
            }
            var rgb = new float[3 * w * h];
            for (int i = 0; i < w * h; i++)
            {
                rgb[3 * i] = pixels[i].r;
                rgb[3 * i + 1] = pixels[i].g;
                rgb[3 * i + 2] = pixels[i].b;
            }
            ramp = new Ramp { Rgb = rgb, Width = w, Height = h, U = (RampWrap)texture.wrapModeU, V = (RampWrap)texture.wrapModeV };
            s_ramps[texture] = ramp;
            return ramp;
        }

        private static (double R, double G, double B) Rgb(Color c) => (c.r, c.g, c.b);

        private static string Show((double R, double G, double B) c) => $"({c.R:F3},{c.G:F3},{c.B:F3})";

        /* One line when the haze's state or body changes, or while it is on its ten-kilometre band of height, with what it was set to. */
        private void Note(string state, (double R, double G, double B) colour)
        {
            double band = state == "on" ? Math.Floor(_altitudeM / 10000) : 0;
            if (state == _loggedState && ReferenceEquals(_body, _loggedBody) && band.Equals(_loggedBand)) return;
            _loggedState = state;
            _loggedBody = _body;
            _loggedBand = band;
            Debug.Log(state == "water"
                ? $"{Tag} view={_view} event=past-haze state=water body={_body.bodyName} altitudeM={_altitudeM:F1} endM={_endM:F1} colour={Show(colour)}"
                : state != "on"
                ? $"{Tag} view={_view} event=past-haze state={state} body={(_body != null ? _body.bodyName : "-")} altitudeM={_altitudeM:F0}"
                : $"{Tag} view={_view} event=past-haze state=on body={_body.bodyName} altitudeM={_altitudeM:F0} perMetre={_perMetre:G4} "
                    + $"endM={_endM:F0} sunUp={PastLight.SunUp:F3} colour={Show(colour)} shareAt10km={AerialFog.Share(_perMetre, 10000):F3} "
                    + $"liveCameraAltitude={_altitude:F0} liveDensityAtViewer={_density:G4}");
        }
    }
}
