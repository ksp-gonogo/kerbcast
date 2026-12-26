using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Kerbcast
{
    internal enum PastGroundState
    {
        /* Nothing can be drawn: no terrain here, or nothing built yet. PastGround.Reason says which. */
        None,
        /* Whole but coarse near the lens. */
        Coarse,
        /* The ring nearest the lens is as fine as it gets for the lens's height; farther ground may still sharpen. */
        Near,
        /* All the ground the lens can see is as fine as it gets. */
        Complete,
    }

    /*
     * Ground for a camera that shows the past. Stock builds terrain only
     * round the active craft as it is now, so a camera looking at another
     * place or time near a body has nothing but a smooth sphere there. This
     * draws the body's real ground round one lens, from its height function,
     * on the vertices stock's own quads would have, so a craft shown landed
     * stands on the ground it stood on.
     *
     * One lens on one body at a time: a craft's cameras close together share one
     * (PastGrounds). Everything here runs on the main
     * thread and outside the terrain's own update.
     *
     * Every frame: Work once, then for each camera that wants it Ready, and
     * round its render Place and Hide. Between Hide and Place every renderer is off
     * and there are no colliders and no shadows cast, so no other camera sees it and
     * nothing touches it.
     *
     * Positions are metres in the body's own frame: that of
     * CelestialBody.bodyTransform and GetRelSurfaceNVector, turning with the
     * body, y toward north.
     */
    internal sealed class PastGround : IDisposable, IPastGround, IPastGroundSink
    {
        private const string Tag = "[Kerbcast][GROUND]";
        private const int Capacity = PastGroundMath.TileCapacity;
        private const double RetryMs = 10000;
        private static readonly string[] ShaderNames = { "KSP/Diffuse", "Legacy Shaders/Diffuse", "Diffuse", "KSP/Scenery/Diffuse" };
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int BumpMapId = Shader.PropertyToID("_BumpMap");
        private static readonly int RimBlendId = Shader.PropertyToID("_rimBlend");
        private static readonly int SpecColorId = Shader.PropertyToID("_SpecColor");
        private static readonly int ShininessId = Shader.PropertyToID("_Shininess");
        /* Where stock's terrain shaders blend their close-up detail out, for the log. */
        private static readonly int GroundTexStartId = Shader.PropertyToID("_groundTexStart");
        private static readonly int GroundTexEndId = Shader.PropertyToID("_groundTexEnd");
        /* Every pass that draws colour, so that a material left with these off draws depth alone. */
        private static readonly string[] SeenPasses = { "ForwardBase", "ForwardAdd", "Deferred", "PrepassBase", "PrepassFinal", "Vertex", "VertexLM", "VertexLMRGBM", "Always", "Meta", "MotionVectors" };
        /* Stock's scaled planet shaders, whose look the ground takes on so that it and the body drawn from farther away are one picture. */
        private const string ScaledShaderPrefix = "Terrain/Scaled Planet";

        /*
         * How the ground is drawn. Scaled: with the scaled body's own material,
         * so colour, light and relief carry on from it; tiles finer than its
         * normal map light by their own shape instead. ScaledFlat: the same
         * with no normal map, as the scaled mesh's tangents do not fit the
         * layout found. Diffuse: the colour map alone, when the scaled body
         * has a material of some other kind.
         */
        private enum Look { Diffuse, ScaledFlat, Scaled }

        private sealed class View
        {
            public Mesh Land, Sea;
            public GameObject LandObject, SeaObject;
            public MeshRenderer LandRenderer, SeaRenderer;
            public int LandStitch = -1, SeaStitch = -1;
            /*
             * Coarse enough that the normal map is finer than its shape, so the
             * land is lit by the map, its normals the sphere's, at every height.
             */
            public bool LandFromMap;
            public Material[] LandWith, SeaWith;
            /* The land is laid out for the terrain's own material (TakeTerrainLook) rather than the scaled one. */
            public bool Terrain;
        }

        private readonly string _name;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly View[] _views = new View[Capacity];
        private readonly View[] _shown = new View[Capacity];
        private int _shownCount;

        private PastGroundTiles _tiles;
        private PqsHeights _heights;
        private int[][] _indices;
        private int _res;
        private Vector3[] _vertices, _normals;
        private Vector4[] _tangents;
        private Vector2[] _uvs;
        private double[] _path = new double[0];

        private GameObject _root;
        private Material _material;
        /* The scaled body's material as copied, with its normal map and with a flat one, and what they were copied from. */
        private Material _relief, _flat, _source;
        /* Draws nothing but the ground's depth, for the craft's shadows to fall on, when the scaled shader has no pass of its own for that. */
        private Material _caster;
        private Material[] _diffuseSet, _reliefSet, _flatSet;
        private Texture2D _flatBump;
        private Look _look;
        private string _lookWhy;
        private int _mapWidth;
        private int _fadeId = -1;
        private MaterialSetDirection _setter;
        private int _setterId;
        private PastGroundUv _layout;
        private CelestialBody _body;
        private PQS _pqs;
        private int _maxLevel, _minLevel;
        private double _radius, _low, _high, _minDetail, _splitAt;
        /* Whether all of the ground is to have the terrain's own look (FollowLook), and whether tiles drawn are still being built for a change of it. */
        private bool _terrainLook, _restyling;
        private Renderer _scaled;
        private string _reason = "nothing asked for yet";
        /* The frame Lead last aimed the ground in. */
        private int _ledFrame = -1;
        private double _retryAt;
        private bool _saidNear, _saidComplete, _disposed;

        /*
         * The finest tiles, those round a lens near the ground, are drawn with
         * a copy of the terrain's own material, so they carry stock's close-up
         * detail (TakeTerrainLook). Null while they are not, and why.
         */
        private Material _terrain, _terrainSource;
        private Material[] _terrainSet;
        private string _terrainWhy = "not set up";
        private PQS.ModiferRequirements _needs;
        private bool _planetUv, _buildTangents, _ranges;
        private PQSMod_MaterialSetDirection[] _directions;
        private Vector4[] _directionsWere;
        private bool _directionsHeld, _terrainFollowed;
        private Color[] _colours;
        private Vector2[] _uv0, _uv2, _uv3, _uv4;

        /* `name` tells this ground's objects and log lines from another's. */
        public PastGround(string name)
        {
            _name = name;
        }

        /* Why the last ground asked for on each body could not be had, until when. */
        private static readonly Dictionary<CelestialBody, KeyValuePair<string, float>> s_refused = new Dictionary<CelestialBody, KeyValuePair<string, float>>();

        /*
         * Why ground on `body` is known not to be had: it has none, or it
         * failed when last tried. Null while nothing stands against it, which
         * says nothing about whether any is built yet.
         */
        public static string WhyNone(CelestialBody body)
        {
            if (body == null) return "no body";
            if (body.pqsController == null) return "no terrain";
            string lacks = WhyNoHeights(body.pqsController);
            if (lacks != null) return lacks;
            if (SurfaceTexture(body.scaledBody != null ? body.scaledBody.GetComponent<Renderer>() : null) == null) return "no surface texture";
            return s_refused.TryGetValue(body, out var why) && Time.realtimeSinceStartup < why.Value ? why.Key : null;
        }

        /* The radius of this ground toward `direction`, in the terrain's axes, as it is built: for what stands on it to be checked against. */
        internal static double SurfaceRadius(PQS pqs, Vector3d direction)
        {
            var heights = new PqsHeights(pqs);
            var d = direction.normalized;
            heights.Begin();
            try { return heights.RadiusAt(d.x, d.y, d.z); }
            finally { heights.End(); }
        }

        /* The sphere's mods as last set up, or null when they cannot be read or it has not been set up. */
        internal static PQSMod[] ModsOf(PQS pqs) => PqsHeights.Mods != null ? PqsHeights.Mods(pqs) : null;

        private static string WhyNoHeights(PQS pqs) => PastGroundMath.WhyNoHeights(
            PqsHeights.Mods != null ? PqsHeights.Mods(pqs) != null : (bool?)null, pqs.radius, pqs.radiusMax, pqs.maxLevel, PQS.cacheSideVertCount, PQS.cacheMeshSize);

        /* How good the ground is for the lens last given to Ready or Place. */
        public PastGroundState State =>
            _reason != null || _tiles == null || _tiles.Drawn.Count == 0 ? PastGroundState.None
            : _tiles.Complete ? PastGroundState.Complete
            : _tiles.NearReady ? PastGroundState.Near
            : PastGroundState.Coarse;

        /* Why there is no ground, or null. */
        public string Reason => _reason ?? (_tiles == null || _tiles.Drawn.Count == 0 ? "not built yet" : null);

        /* How many positions of the prepared path, from its start, have all their ground built. Falls back if the lens needs their tiles. */
        public int PreparedCount => _tiles != null && _reason == null ? _tiles.PreparedCount : 0;

        /*
         * Gives the first `count` positions the lens will pass through on
         * `body`, in order, to build ground for ahead of time. A new path
         * replaces the last and is looked at from its start, so call this
         * when the path changes and not every frame. Tiles are freed behind
         * the lens as it moves along. Returns null, or why this body has no
         * ground.
         */
        public string Prepare(CelestialBody body, Vector3d[] lenses, int count)
        {
            if (!Bind(body)) return _reason;
            if (_path.Length < 3 * count) _path = new double[3 * count];
            for (int i = 0; i < count; i++)
            {
                _path[3 * i] = lenses[i].x;
                _path[3 * i + 1] = lenses[i].y;
                _path[3 * i + 2] = lenses[i].z;
            }
            _tiles.PreparePath(_path, count);
            return null;
        }

        /* Builds for about `budgetMs`: ground for the lens last placed, nearest ring first, then for the path. Call once a frame, not from inside a render. */
        public void Work(double budgetMs)
        {
            if (_tiles == null || _reason != null || !Alive()) return;
            _tiles.Work(budgetMs);
            CheckFailure();
        }

        /*
         * Aims the ground at its leading camera's lens, once a frame before
         * any camera renders. Cameras sharing it then draw what was planned
         * for that lens rather than each planning afresh for its own.
         */
        public void Lead(CelestialBody body, Vector3d lens)
        {
            if (!Bind(body)) return;
            FollowLook(body, lens);
            _tiles.Aim(lens.x, lens.y, lens.z);
            CheckFailure();
            _ledFrame = Time.frameCount;
        }

        /* Settles the ground for a lens at `lens` without showing any. Null when Place would show it, else why it would not. */
        public string Ready(CelestialBody body, Vector3d lens)
        {
            if (!Bind(body)) return _reason;
            if (SurfaceTexture(_scaled) == null) return "no surface texture";
            if (_ledFrame == Time.frameCount) _tiles.Settle(lens.x, lens.y, lens.z);
            else
            {
                FollowLook(body, lens);
                _tiles.Aim(lens.x, lens.y, lens.z);
            }
            CheckFailure();
            return Reason ?? (_tiles.Usable ? null : "still coarse");
        }

        /*
         * Shows the ground for a lens at `lens`, on `layer`, until Hide.
         * `origin` is any point near the lens, in the body's frame, that is to
         * land at `originWorld` in the scene, with `rotation` turning the
         * body's frame into the scene's; everything is worked out from it in
         * doubles, so what Unity gets stays small near the lens. Returns null
         * when ground is shown, else why not; State then says how good it is.
         */
        public string Place(CelestialBody body, Vector3d lens, Vector3d origin, Vector3 originWorld, Quaternion rotation, int layer)
        {
            Hide();
            string why = Ready(body, lens);
            if (why != null) return why;
            var texture = SurfaceTexture(_scaled);

            if (_root == null) _root = new GameObject($"Kerbcast_{_name}_PastGround");
            var t = _root.transform;
            t.position = originWorld;
            t.rotation = rotation;
            if (_look == Look.Diffuse)
            {
                if (!ReferenceEquals(_material.mainTexture, texture)) _material.mainTexture = texture;
                _material.mainTextureScale = _scaled.sharedMaterial.mainTextureScale;
                _material.mainTextureOffset = _scaled.sharedMaterial.mainTextureOffset;
            }
            else FollowScaled(t);

            bool under = lens.sqrMagnitude < _pqs.radius * _pqs.radius;
            _terrainFollowed = false;
            var drawn = _tiles.Drawn;
            for (int i = 0; i < drawn.Count; i++)
            {
                var tile = drawn[i].Tile;
                int stitch = drawn[i].Stitch;
                var view = _views[tile.Slot];
                var at = new Vector3((float)(tile.X - origin.x), (float)(tile.Y - origin.y), (float)(tile.Z - origin.z));
                if (view.Terrain && !_terrainFollowed) FollowTerrain(t, body, lens.magnitude - body.Radius);
                /* The sea bed only shows where some of it is above the sea, or to a lens under it. */
                if (!tile.HasSea || tile.MaxHeight >= 0 || under)
                    Show(view.Land, ref view.LandObject, ref view.LandRenderer, ref view.LandStitch, ref view.LandWith, stitch, at, layer,
                        view.Terrain ? _terrainSet : Drawn(view.LandFromMap));
                if (tile.HasSea) Show(view.Sea, ref view.SeaObject, ref view.SeaRenderer, ref view.SeaStitch, ref view.SeaWith, stitch, at, layer, Drawn(true));
                _shown[_shownCount++] = view;
            }
            SayProgress();
            return null;
        }

        /*
         * Metres from a lens at `lens` down to the ground below it, as this
         * ground is built. NaN while this ground has none on `body`; infinity
         * when the lens is above the highest ground by more than the top
         * PastGroundMath.HeightMarksM, so no height is worked out.
         */
        public double HeightOver(CelestialBody body, Vector3d lens)
        {
            if (_disposed || _reason != null || _heights == null || !ReferenceEquals(body, _body)) return double.NaN;
            double r = lens.magnitude;
            if (!(r > 0)) return double.NaN;
            if (r - _high > PastGroundMath.HeightMarksM[PastGroundMath.HeightMarksM.Length - 1]) return double.PositiveInfinity;
            try
            {
                _heights.Begin();
                return r - _heights.RadiusAt(lens.x / r, lens.y / r, lens.z / r);
            }
            catch (Exception)
            {
                return double.NaN;
            }
            finally { _heights.End(); }
        }

        /* Takes the ground out of every camera's sight. Safe to call at any time. */
        public void Hide()
        {
            ReleaseDirections();
            for (int i = 0; i < _shownCount; i++)
            {
                var view = _shown[i];
                if (view.LandRenderer != null) view.LandRenderer.enabled = false;
                if (view.SeaRenderer != null) view.SeaRenderer.enabled = false;
                _shown[i] = null;
            }
            _shownCount = 0;
        }

        /* Destroys everything drawn. Call from the owner's teardown; the object is of no use after. */
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Hide();
            DropViews();
            if (_root != null) UnityEngine.Object.Destroy(_root);
            if (_material != null) UnityEngine.Object.Destroy(_material);
            DropScaled();
            DropTerrain();
            if (_caster != null) UnityEngine.Object.Destroy(_caster);
            if (_flatBump != null) UnityEngine.Object.Destroy(_flatBump);
            _tiles = null;
            _body = null;
            _reason = "disposed";
        }

        private bool Alive() => _body != null && _pqs != null;

        /*
         * Readies the tiles for `body`, from scratch when it, or its terrain's
         * detail or limits, is not what they were built for. Stock resetting
         * the sphere or starting it again changes neither, so the tiles stay;
         * a new detail setting reaches a sphere when it next starts. A body found to
         * have no usable ground is asked again only every few seconds. Tiles
         * hold no scene objects, so a scene change costs nothing here: Place
         * makes new ones.
         */
        private bool Bind(CelestialBody body)
        {
            if (_disposed) return false;
            if (body == null)
            {
                _body = null;
                _reason = "no body";
                return false;
            }
            var pqs = body.pqsController;
            bool same = ReferenceEquals(body, _body) && ReferenceEquals(pqs, _pqs)
                && (pqs == null || (pqs.maxLevel == _maxLevel && pqs.radius.Equals(_radius) && pqs.radiusMin.Equals(_low) && pqs.radiusMax.Equals(_high)
                    && pqs.minLevel == _minLevel && pqs.minDetailDistance.Equals(_minDetail) && pqs.subdivisionThreshold.Equals(_splitAt)));
            if (same && _reason == null && Alive()) return true;
            if (same && _reason != null && _clock.Elapsed.TotalMilliseconds < _retryAt) return false;

            Hide();
            _body = body;
            _pqs = pqs;
            _maxLevel = pqs != null ? pqs.maxLevel : 0;
            _radius = pqs != null ? pqs.radius : 0;
            _low = pqs != null ? pqs.radiusMin : 0;
            _high = pqs != null ? pqs.radiusMax : 0;
            _minLevel = pqs != null ? pqs.minLevel : 0;
            _minDetail = pqs != null ? pqs.minDetailDistance : 0;
            _splitAt = pqs != null ? pqs.subdivisionThreshold : 0;
            _saidNear = _saidComplete = false;
            _terrainLook = _restyling = false;
            try
            {
                _reason = Start(body, pqs);
            }
            catch (Exception ex)
            {
                _reason = $"set-up threw {PastGroundMath.Thrown(ex)}";
            }
            if (_reason == null)
            {
                s_refused.Remove(body);
                SayStarted();
                return true;
            }
            SayNone();
            return false;
        }

        /* Null, or why `body` cannot have ground. */
        private string Start(CelestialBody body, PQS pqs)
        {
            if (pqs == null) return "no terrain";
            string lacks = WhyNoHeights(pqs);
            if (lacks != null) return lacks;
            int res = PQS.cacheSideVertCount - 1;
            var faces = Faces();
            if (faces == null) return "terrain faces not known";

            var scaled = body.scaledBody;
            _scaled = scaled != null ? scaled.GetComponent<Renderer>() : null;
            var filter = scaled != null ? scaled.GetComponent<MeshFilter>() : null;
            var mesh = filter != null ? filter.sharedMesh : null;
            if (_scaled == null || mesh == null) return "no scaled mesh";
            if (!mesh.isReadable) return "scaled mesh not readable";
            var uv = FitUv(mesh);
            if (!uv.Ok) return "surface texture laid out some other way";
            _layout = uv;
            if (!TakeScaledLook(body, mesh, uv))
            {
                if (_material == null)
                {
                    Shader shader = null;
                    foreach (var name in ShaderNames)
                    {
                        shader = Shader.Find(name);
                        if (shader != null) break;
                    }
                    if (shader == null) return "no shader";
                    _material = new Material(shader) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                    _diffuseSet = new[] { _material };
                }
                _look = Look.Diffuse;
            }

            if (_tiles == null || res != _res)
            {
                DropViews();
                _res = res;
                int n = (res + 1) * (res + 1);
                _vertices = new Vector3[n];
                _normals = new Vector3[n];
                _tangents = new Vector4[n];
                _uvs = new Vector2[n];
                _colours = new Color[n];
                _uv0 = new Vector2[n];
                _uv2 = new Vector2[n];
                _uv3 = new Vector2[n];
                _uv4 = new Vector2[n];
                _indices = PastGroundGrid.BuildIndices(res);
                _tiles = new PastGroundTiles(res, Capacity, this, () => _clock.Elapsed.TotalMilliseconds);
            }
            _heights = new PqsHeights(pqs);
            _terrainWhy = TakeTerrainLook(pqs);
            _tiles.Reset(new PastGroundGrid(pqs.radius, res, pqs.maxLevel, faces), _heights, pqs.radiusMin, pqs.radiusMax, body.ocean, uv,
                SurfaceFrom(false), Split(pqs));
            return null;
        }

        private static PastGroundSplit Split(PQS pqs) => new PastGroundSplit(pqs.radius, pqs.minDetailDistance, pqs.subdivisionThreshold, pqs.minLevel, pqs.maxLevel);

        /* The level from which tiles take the terrain's own look: every level with `all`, else the finest alone, and none when it cannot be had. */
        private int SurfaceFrom(bool all) => _terrainWhy != null ? int.MaxValue : all ? 0 : _pqs.maxLevel;

        /*
         * Gives the whole ground the terrain's own look while a lens at `lens`
         * is low enough that stock draws any of its terrain, and the setting
         * allows it, and the scaled look past the finest tiles otherwise.
         * Within the planet fade the terrain's material is faded as stock
         * fades it (FollowTerrain), over the body's sphere drawn behind. A
         * change has the tiles built again a slice at a time, each drawn as
         * it was until it is.
         */
        private void FollowLook(CelestialBody body, Vector3d lens)
        {
            if (_terrainWhy != null) return;
            double altitude = lens.magnitude - body.Radius, below = PastHaze.TerrainSeenTo(body);
            bool on = TerrainLookSetting;
            bool look = on && PastGroundMath.TerrainLook(_terrainLook, altitude, below);
            if (look == _terrainLook) return;
            _terrainLook = look;
            _tiles.SetSurfaceFrom(SurfaceFrom(look));
            _restyling = true;
            Debug.Log($"{Tag} event=past-ground name={_name} body={body.bodyName} state=restyling ground={(look ? "terrain" : "scaled")} altitude={altitude:F0} "
                + $"terrainSeenTo={below:F0} margin={PastGroundMath.LookMarginM(below):F0} setting={(on ? "on" : "off")} tiles={_tiles.Drawn.Count}");
        }

        private static int s_settingFrame = -1;
        private static bool s_setting = true, s_settingLogged;

        /* The save's switch for the terrain's own look on all of the ground (KerbcastGameParameters), read once a frame, its changes logged. */
        private static bool TerrainLookSetting
        {
            get
            {
                if (Time.frameCount == s_settingFrame) return s_setting;
                s_settingFrame = Time.frameCount;
                bool on = true;
                try
                {
                    var game = HighLogic.CurrentGame;
                    var p = game != null && game.Parameters != null ? game.Parameters.CustomParams<KerbcastGameParameters>() : null;
                    if (p != null) on = p.PastGroundTerrainLook;
                }
                catch (Exception) { }
                if (on != s_setting || !s_settingLogged)
                    Debug.Log($"{Tag} event=setting name=PastGroundTerrainLook state={(on ? "on" : "off")}");
                s_settingLogged = true;
                s_setting = on;
                return on;
            }
        }

        private void CheckFailure()
        {
            if (_tiles.Failure == null || _reason != null) return;
            _reason = _tiles.Failure;
            SayNone();
        }

        private void SayStarted()
        {
            string mods = PqsHeights.Mods != null ? PqsHeights.Mods(_pqs).Length.ToString() : "unknown";
            Debug.Log($"{Tag} event=past-ground name={_name} body={_body.bodyName} state=started maxLevel={_pqs.maxLevel} cells={_res} "
                + $"vertexSpacing={PastGroundMath.TileWidthM(_pqs.radius, _pqs.maxLevel) / _res:F1}m sea={_body.ocean} decals={(_heights.Full ? "all" : "as-stock-left-them")} "
                + $"sphere={(_pqs.isActive ? "active" : _pqs.isStarted ? "started" : "reset")} mods={mods} "
                + $"look={LookName(_look)} shader=\"{(_look == Look.Diffuse ? _material.shader.name : _flat.shader.name)}\" "
                + $"shadowsOn={(_look == Look.Diffuse || OwnsCaster(_flat.shader) ? "own-pass" : _caster != null ? "depth-copy" : "none")} "
                + $"rim={(_look != Look.Diffuse && _flat.HasProperty(RimBlendId) ? "off" : "none")} {PastHaze.Describe(_body)} "
                + (_look == Look.Scaled ? $"reliefMapFromM={2 * Math.PI * _pqs.radius / _mapWidth:F0} reliefMapAtEveryHeight" : $"why=\"{_lookWhy}\"")
                + Spec() + Near() + $" split=stock minDetail={_tiles.Split.DetailDistance:G4} splitThreshold={_tiles.Split.Threshold:G4} minLevel={_tiles.Split.MinLevel} "
                + $"cutWithinM={_tiles.Split.ThresholdM(0):F0}/2^level");
        }

        /* The copies' specular colour and shininess, for the log: the scaled shader lights them with a specular term stock's terrain does not have. */
        private string Spec()
        {
            if (_look == Look.Diffuse || _flat == null) return "";
            string colour = _flat.HasProperty(SpecColorId) ? $" spec=({_flat.GetColor(SpecColorId).r:F3},{_flat.GetColor(SpecColorId).g:F3},{_flat.GetColor(SpecColorId).b:F3})" : " spec=none";
            string shine = _flat.HasProperty(ShininessId) ? $" shininess={_flat.GetFloat(ShininessId):F3}" : " shininess=none";
            return colour + shine;
        }

        /* How the finest tiles are drawn: with the terrain's own material, and what its mods give each vertex, or why not. */
        private string Near()
        {
            if (_terrainWhy != null) return $" near=scaled nearWhy=\"{_terrainWhy}\"";
            return $" near=terrain nearShader=\"{_terrain.shader.name}\" nearLevel={_maxLevel} needs=0x{(int)_needs:X} uv={(_planetUv ? "planet-relative" : (_needs & PQS.ModiferRequirements.UVSphereCoords) != 0 ? "sphere" : "grid")} "
                + $"tangents={((_needs & PQS.ModiferRequirements.MeshAssignTangents) == 0 && !_buildTangents ? "none" : _buildTangents ? "built" : "ranges")} "
                + $"sunDirections={_directions.Length} nearShadowsOn={(OwnsCaster(_terrain.shader) ? "own-pass" : _caster != null ? "depth-copy" : "none")}"
                + (_terrain.HasProperty(GroundTexStartId) && _terrain.HasProperty(GroundTexEndId)
                    ? $" detailM={_terrain.GetFloat(GroundTexStartId):G4}-{_terrain.GetFloat(GroundTexEndId):G4}" : " detailM=none");
        }

        private void SayNone()
        {
            _retryAt = _clock.Elapsed.TotalMilliseconds + RetryMs;
            if (_body != null) s_refused[_body] = new KeyValuePair<string, float>(_reason, Time.realtimeSinceStartup + (float)(2 * RetryMs / 1000));
            Debug.Log($"{Tag} event=past-ground name={_name} body={(_body != null ? _body.bodyName : "-")} state=none reason=\"{_reason}\"");
        }

        /*
         * The ground's progress: near and complete once each after it begins,
         * and restyled once a change of look has reached every tile drawn.
         * rebuildMs is the building time since the ground began or its look
         * last changed, and rebuildFrameMsWorst the most of that in one frame.
         */
        private void SayProgress()
        {
            if (_restyling && _tiles.Unstyled == 0 && _tiles.NearReady)
            {
                _restyling = false;
                Debug.Log($"{Tag} event=past-ground name={_name} body={_body.bodyName} state=restyled ground={(_terrainLook ? "terrain" : "scaled")} "
                    + $"tiles={_tiles.Drawn.Count} built={_tiles.ReadyCount} {Cost()}");
            }
            if (_saidComplete || (_saidNear && !_tiles.Complete) || !_tiles.NearReady) return;
            _saidNear = true;
            _saidComplete = _tiles.Complete;
            Debug.Log($"{Tag} event=past-ground name={_name} body={_body.bodyName} state={(_tiles.Complete ? "complete" : "near")} "
                + $"tiles={_tiles.Drawn.Count} built={_tiles.ReadyCount} heights={_tiles.Samples} workMs={_tiles.WorkMs:F0} "
                + $"usPerHeight={(_tiles.Samples > 0 ? _tiles.WorkMs * 1000 / _tiles.Samples : 0):F1} ground={(_terrainLook ? "terrain" : "scaled")} "
                + $"unstyled={_tiles.Unstyled} {Cost()}");
        }

        private string Cost() => $"rebuildMs={_tiles.RebuildMs:F0} rebuildFrameMsWorst={_tiles.RebuildWorstMs:F1}";

        private static Texture SurfaceTexture(Renderer scaled)
        {
            var material = scaled != null ? scaled.sharedMaterial : null;
            return material != null && material.HasProperty(MainTexId) ? material.mainTexture : null;
        }

        /*
         * Takes the scaled body's look when its material is a scaled planet
         * shader. False leaves the Diffuse look to be set up instead. The
         * normal map is used only when the scaled mesh's own tangents are the
         * ones this ground's layout gives, so its relief lights the same here.
         */
        private bool TakeScaledLook(CelestialBody body, Mesh mesh, PastGroundUv uv)
        {
            DropScaled();
            var source = _scaled.sharedMaterial;
            if (!IsScaledLook(source))
            {
                _lookWhy = $"scaled body drawn with {(source != null && source.shader != null ? source.shader.name : "nothing")}";
                return false;
            }
            var bump = source.HasProperty(BumpMapId) ? source.GetTexture(BumpMapId) : null;
            bool? fits = bump != null ? uv.TangentsMatch(Floats(mesh.vertices), Floats(mesh.normals), Floats(mesh.tangents), mesh.vertexCount) : null;
            _look = fits == true ? Look.Scaled : Look.ScaledFlat;
            _lookWhy = bump == null ? "no normal map" : fits == null ? "scaled mesh has no tangents" : fits == false ? "scaled mesh tangents laid out some other way" : null;
            _mapWidth = _look == Look.Scaled ? bump.width : 0;
            if (_flatBump == null)
            {
                _flatBump = new Texture2D(1, 1, TextureFormat.RGBA32, false, true) { name = "Kerbcast_PastGround_FlatBump", hideFlags = HideFlags.DontUnloadUnusedAsset };
                /* Level as the scaled planet shaders read a normal map, from A and G, and as a plain RGB one is read. */
                _flatBump.SetPixel(0, 0, new Color(0.5f, 0.5f, 1f, 0.5f));
                _flatBump.Apply(false, true);
            }
            if (_caster == null && !OwnsCaster(source.shader)) _caster = MakeCaster();
            CopyScaled(source);
            var fader = body.scaledBody.GetComponent<ScaledSpaceFader>();
            _fadeId = fader != null && !string.IsNullOrEmpty(fader.floatName) ? Shader.PropertyToID(fader.floatName) : -1;
            _setter = body.scaledBody.GetComponent<MaterialSetDirection>();
            _setterId = _setter != null && !string.IsNullOrEmpty(_setter.valueName) ? Shader.PropertyToID(_setter.valueName) : -1;
            return true;
        }

        /*
         * Readies the terrain's own look for the finest tiles: a copy of the
         * material stock draws the sphere's quads with at the shader quality
         * in force, given what stock's mods give each vertex of a quad
         * (PqsHeights.SurfaceAt, UploadTerrain). Null, or why the finest tiles
         * keep the scaled look. Stock materials that differ quad by quad, or
         * a layout a quad of its own would give, cannot be had without a
         * quad, so those keep it.
         */
        private string TakeTerrainLook(PQS pqs)
        {
            DropTerrain();
            var source = pqs.surfaceMaterial;
            if (source == null || source.shader == null) return "no terrain material";
            if (!source.shader.isSupported) return $"terrain shader {source.shader.name} not supported";
            if (!PqsHeights.CanSurface || PqsHeights.Needs == null) return "terrain build not reachable";
            if (!pqs.useSharedMaterial) return "terrain drawn with a material for each quad";
            var needs = PqsHeights.Needs(pqs);
            if ((needs & PQS.ModiferRequirements.UVQuadCoords) != 0 && (needs & PQS.ModiferRequirements.UVSphereCoords) == 0) return "terrain laid out quad by quad";
            var mods = PqsHeights.Mods(pqs);
            if (mods == null) return "terrain mods not listed";
            var directions = new List<PQSMod_MaterialSetDirection>();
            bool planetUv = false, ranges = false;
            foreach (var mod in mods)
            {
                if (mod == null) continue;
                if (mod is PQSMod_TextureAtlas atlas && atlas.CanTextureAtlasModBeUsed()) return "terrain atlas, at the highest shader quality, is laid out quad by quad";
                if (mod is PQSMod_UVPlanetRelativePosition) planetUv = true;
                if (mod is PQSMod_TangentTextureRanges) ranges = true;
                if (mod is PQSMod_MaterialSetDirection direction && !string.IsNullOrEmpty(direction.valueName)) directions.Add(direction);
            }
            _needs = needs;
            _planetUv = planetUv;
            _ranges = ranges;
            _buildTangents = (needs & PQS.ModiferRequirements.MeshBuildTangents) != 0 || pqs.buildTangents;
            _directions = directions.ToArray();
            _directionsWere = new Vector4[_directions.Length];
            if (_caster == null && !OwnsCaster(source.shader)) _caster = MakeCaster();
            CopyTerrain(source);
            return null;
        }

        private void CopyTerrain(Material source)
        {
            if (_terrain != null) UnityEngine.Object.Destroy(_terrain);
            _terrainSource = source;
            _terrain = Copy(source);
            _terrain.name = "Kerbcast_PastGround_Terrain";
            _terrainSet = OwnsCaster(source.shader) || _caster == null ? new[] { _terrain } : new[] { _terrain, _caster };
        }

        private void DropTerrain()
        {
            if (_terrain != null) UnityEngine.Object.Destroy(_terrain);
            _terrain = _terrainSource = null;
            _terrainSet = null;
            _directions = new PQSMod_MaterialSetDirection[0];
            _directionsWere = new Vector4[0];
        }

        /*
         * Brings the copy up to the terrain material as it is now, then sets
         * what stock sets on it for the eye's height (its planet fade), and
         * the Sun's direction in the ground's axes for the mods that hand it
         * to the shader, held until Hide. A changed shader quality gives the
         * terrain a new material, taken up here.
         */
        private void FollowTerrain(Transform root, CelestialBody body, double altitudeM)
        {
            _terrainFollowed = true;
            if (_terrain == null) return;
            var source = _pqs.surfaceMaterial;
            if (source != null && !ReferenceEquals(source, _terrainSource) && source.shader != null && source.shader.isSupported) CopyTerrain(source);
            else if (source != null && ReferenceEquals(source, _terrainSource))
            {
                _terrain.CopyPropertiesFromMaterial(source);
                _terrain.renderQueue = -1;
            }
            if (PastHaze.TerrainFadeAt(body, altitudeM, out string fade, out float value) && _terrain.HasProperty(fade)) _terrain.SetFloat(fade, value);
            if (_directions.Length == 0) return;
            if (!_directionsHeld)
                for (int i = 0; i < _directions.Length; i++)
                    if (_directions[i] != null) _directionsWere[i] = Shader.GetGlobalVector(_directions[i].valueName);
            _directionsHeld = true;
            var sun = Sun.Instance != null ? Sun.Instance.transform : null;
            for (int i = 0; i < _directions.Length; i++)
            {
                var d = _directions[i];
                var from = d != null && d.target != null ? d.target : sun;
                if (d != null && from != null) Shader.SetGlobalVector(d.valueName, root.InverseTransformDirection(from.forward).normalized);
            }
        }

        /* Puts back the Sun's directions FollowTerrain set. */
        private void ReleaseDirections()
        {
            if (!_directionsHeld) return;
            _directionsHeld = false;
            for (int i = 0; i < _directions.Length; i++)
                if (_directions[i] != null) Shader.SetGlobalVector(_directions[i].valueName, _directionsWere[i]);
        }

        private static bool IsScaledLook(Material m) =>
            m != null && m.shader != null && m.shader.isSupported && m.shader.name.StartsWith(ScaledShaderPrefix, StringComparison.Ordinal) && m.HasProperty(MainTexId);

        /* Drawn in the shader's own queue, as opaque ground among the craft, whatever queue the scaled scene sorts the body into. */
        private static Material Copy(Material source) =>
            new Material(source) { name = "Kerbcast_PastGround", hideFlags = HideFlags.DontUnloadUnusedAsset, renderQueue = -1 };

        /*
         * Brings the copies up to the scaled material as it is now, then sets
         * what stock sets on the body for its own view: fully faded in, and
         * the light's direction in the ground's axes for shaders that take it.
         * The rim, the body's air as seen from afar, is left off: this ground
         * stands where stock draws its terrain, which is opaque, has none,
         * and whose air is its haze (PastHaze).
         */
        private void FollowScaled(Transform root)
        {
            var source = _scaled.sharedMaterial;
            if (!ReferenceEquals(source, _source) && IsScaledLook(source))
            {
                /* The fader makes the body's material its own the first time it writes to it. */
                DropScaled();
                CopyScaled(source);
            }
            if (ReferenceEquals(source, _source))
            {
                /* The copy brings the source's render queue too, which Copy keeps off. */
                _relief.CopyPropertiesFromMaterial(source);
                _relief.renderQueue = -1;
                _flat.CopyPropertiesFromMaterial(source);
                _flat.renderQueue = -1;
            }
            if (_flat.HasProperty(BumpMapId)) _flat.SetTexture(BumpMapId, _flatBump);
            if (_look != Look.Scaled && _relief.HasProperty(BumpMapId)) _relief.SetTexture(BumpMapId, _flatBump);
            if (_flat.HasProperty(RimBlendId))
            {
                _relief.SetFloat(RimBlendId, 0f);
                _flat.SetFloat(RimBlendId, 0f);
            }
            if (_fadeId != -1 && _flat.HasProperty(_fadeId))
            {
                _relief.SetFloat(_fadeId, 1f);
                _flat.SetFloat(_fadeId, 1f);
            }
            if (_setterId != -1 && _setter != null && _setter.target != null && _flat.HasProperty(_setterId))
            {
                Vector4 toward = root.InverseTransformDirection(_setter.target.forward).normalized;
                _relief.SetVector(_setterId, toward);
                _flat.SetVector(_setterId, toward);
            }
        }

        /* What draws ground lit by the normal map, or by its own shape. */
        private Material[] Drawn(bool fromMap) => _look == Look.Diffuse ? _diffuseSet : fromMap && _look == Look.Scaled ? _reliefSet : _flatSet;

        private void CopyScaled(Material source)
        {
            _source = source;
            _relief = Copy(source);
            _flat = Copy(source);
            bool cast = OwnsCaster(source.shader) || _caster == null;
            _reliefSet = cast ? new[] { _relief } : new[] { _relief, _caster };
            _flatSet = cast ? new[] { _flat } : new[] { _flat, _caster };
        }

        private static bool OwnsCaster(Shader shader)
        {
            var lightMode = new UnityEngine.Rendering.ShaderTagId("LightMode");
            for (int i = 0; i < shader.passCount; i++)
                if (string.Equals(shader.FindPassTagValue(i, lightMode).name, "ShadowCaster", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /* Null when there is no shader to make one from: the ground then takes no shadows. */
        private static Material MakeCaster()
        {
            foreach (var name in ShaderNames)
            {
                var shader = Shader.Find(name);
                if (shader == null) continue;
                /* Ahead of the ground's own material, which would cover it at the same depth were any colour pass left on. */
                var caster = new Material(shader) { name = "Kerbcast_PastGround_Depth", hideFlags = HideFlags.DontUnloadUnusedAsset, renderQueue = 1999 };
                foreach (var pass in SeenPasses) caster.SetShaderPassEnabled(pass, false);
                return caster;
            }
            return null;
        }

        private void DropScaled()
        {
            if (_relief != null) UnityEngine.Object.Destroy(_relief);
            if (_flat != null) UnityEngine.Object.Destroy(_flat);
            _relief = _flat = _source = null;
            _reliefSet = _flatSet = null;
        }

        private static string LookName(Look look) => look == Look.Scaled ? "scaled" : look == Look.ScaledFlat ? "scaled-flat" : "diffuse";

        private static float[] Floats(Vector3[] v)
        {
            var f = new float[3 * v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                f[3 * i] = v[i].x;
                f[3 * i + 1] = v[i].y;
                f[3 * i + 2] = v[i].z;
            }
            return f;
        }

        private static float[] Floats(Vector4[] v)
        {
            var f = new float[4 * v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                f[4 * i] = v[i].x;
                f[4 * i + 1] = v[i].y;
                f[4 * i + 2] = v[i].z;
                f[4 * i + 3] = v[i].w;
            }
            return f;
        }

        /* Stock's six faces, turned by the very calls PQ.SetupQuad makes, or null if they are not the quarter turns expected. */
        private static PastGroundFace[] Faces()
        {
            var axes = new[] { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
            var faces = new PastGroundFace[6];
            for (int i = 0; i < 6; i++)
            {
                var turn = Quaternion.FromToRotation(Vector3.up, axes[i]);
                var m = Matrix4x4.TRS(Vector3.zero, turn, Vector3.one);
                QuaternionD exact = turn;
                Vector3d u = exact * Vector3d.right, v = exact * Vector3d.forward;
                faces[i] = new PastGroundFace((int)axes[i].x, (int)axes[i].y, (int)axes[i].z,
                    new[] { m.m00, m.m02, m.m10, m.m12, m.m20, m.m22 }, new[] { u.x, v.x, u.y, v.y, u.z, v.z });
                if (!faces[i].Square) return null;
            }
            return faces;
        }

        private static PastGroundUv FitUv(Mesh mesh)
        {
            var v = mesh.vertices;
            var t = mesh.uv;
            if (t.Length != v.Length) return default;
            var vertices = new float[3 * v.Length];
            var uv = new float[2 * v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                vertices[3 * i] = v[i].x;
                vertices[3 * i + 1] = v[i].y;
                vertices[3 * i + 2] = v[i].z;
                uv[2 * i] = t[i].x;
                uv[2 * i + 1] = t[i].y;
            }
            return PastGroundUv.Fit(vertices, uv, v.Length);
        }

        void IPastGroundSink.Built(PastGroundTile tile, PastGroundMesh mesh)
        {
            var view = _views[tile.Slot] ?? (_views[tile.Slot] = new View());
            for (int i = 0; i < _uvs.Length; i++) _uvs[i] = new Vector2(mesh.Uv[2 * i], mesh.Uv[2 * i + 1]);
            bool terrain = mesh.HasSurface && _terrainSet != null;
            /* A slot's mesh keeps the channels it was last given, which the other look's layout does not overwrite. */
            if (view.Terrain != terrain && view.Land != null)
            {
                view.Land.Clear(false);
                view.LandStitch = -1;
            }
            view.Terrain = terrain;
            view.LandFromMap = !terrain && _look == Look.Scaled && PastGroundMath.ReliefFromMap(_radius, PastGroundGrid.LevelOf(tile.Key), _res, _mapWidth);
            if (terrain) UploadTerrain(ref view.Land, ref view.LandStitch, tile, mesh);
            else Upload(ref view.Land, ref view.LandStitch, mesh.Positions, view.LandFromMap ? mesh.SeaNormals : mesh.Normals, mesh.SeaNormals);
            if (tile.HasSea) Upload(ref view.Sea, ref view.SeaStitch, mesh.SeaPositions, mesh.SeaNormals, mesh.SeaNormals);
        }

        /*
         * Lays a tile out as PQS.BuildQuad and its mods would lay the same
         * quad out for the terrain's material: the custom or sphere normals,
         * the colour channel, the map, quad-grid or planet-relative UVs
         * (PQSMod_UVPlanetRelativePosition: position x and y, then z and
         * steepness), the extra UV pairs the mods ask for, and the tangents.
         * Stock's vertex order is the tile's backwards.
         */
        private void UploadTerrain(ref Mesh mesh, ref int stitch, PastGroundTile tile, PastGroundMesh built)
        {
            var needs = _needs;
            bool custom = (needs & PQS.ModiferRequirements.MeshCustomNormals) != 0;
            bool sphereUv = (needs & PQS.ModiferRequirements.UVSphereCoords) != 0;
            bool colours = (needs & PQS.ModiferRequirements.MeshColorChannel) != 0;
            bool uv2 = _planetUv || (needs & PQS.ModiferRequirements.MeshUV2) != 0;
            bool uv3 = (needs & PQS.ModiferRequirements.MeshUV3) != 0;
            bool uv4 = (needs & PQS.ModiferRequirements.MeshUV4) != 0;
            bool tangents = _buildTangents || (needs & PQS.ModiferRequirements.MeshAssignTangents) != 0;
            float[] p = built.Positions, n = custom ? built.Normals : built.SeaNormals, f = built.Surface;
            int side = _res + 1, last = _vertices.Length - 1;
            var tan2 = PQS.tan2;
            for (int i = 0; i < _vertices.Length; i++)
            {
                int o = PastGroundMesh.SurfaceStride * i, k = last - i;
                var normal = new Vector3(n[3 * i], n[3 * i + 1], n[3 * i + 2]);
                _vertices[i] = new Vector3(p[3 * i], p[3 * i + 1], p[3 * i + 2]);
                _normals[i] = normal;
                double x = tile.X + p[3 * i], y = tile.Y + p[3 * i + 1], z = tile.Z + p[3 * i + 2];
                _colours[i] = colours ? new Color(f[o], f[o + 1], f[o + 2], f[o + 3]) : Color.white;
                if (_planetUv)
                {
                    double l = Math.Sqrt(x * x + y * y + z * z);
                    _uv0[i] = new Vector2((float)x, (float)y);
                    _uv2[i] = new Vector2((float)z, (float)(1.0 - (x * normal.x + y * normal.y + z * normal.z) / l));
                }
                else
                {
                    _uv0[i] = sphereUv ? new Vector2(f[o + 4], f[o + 5]) : new Vector2((float)(k % side) / side, (float)(k / side) / side);
                    _uv2[i] = new Vector2(f[o + 6], f[o + 7]);
                }
                _uv3[i] = new Vector2(f[o + 8], f[o + 9]);
                _uv4[i] = new Vector2(f[o + 10], f[o + 11]);
                if (!tangents) continue;
                if (_buildTangents)
                {
                    /* PQS.BuildTangents: any square to the normal, handed by the flat quad's own. */
                    var tangent = Vector3.zero;
                    Vector3.OrthoNormalize(ref normal, ref tangent);
                    float w = tan2 != null && k < tan2.Length && Vector3.Dot(Vector3.Cross(normal, tangent), tan2[k]) < 0f ? -1f : 1f;
                    _tangents[i] = new Vector4(tangent.x, tangent.y, tangent.z, w);
                }
                /* The flat quad's own, as PQS.CreateCache works it out, with PQSMod_TangentTextureRanges' value in x. */
                else _tangents[i] = new Vector4(_ranges ? f[o + 12] : -1f, 0f, 0f, -1f);
            }
            if (mesh == null)
            {
                mesh = new Mesh { name = "Kerbcast_PastGround", hideFlags = HideFlags.DontUnloadUnusedAsset };
                stitch = -1;
            }
            mesh.vertices = _vertices;
            mesh.normals = _normals;
            mesh.colors = _colours;
            mesh.uv = _uv0;
            if (uv2) mesh.uv2 = _uv2;
            if (uv3) mesh.uv3 = _uv3;
            if (uv4) mesh.uv4 = _uv4;
            if (tangents) mesh.tangents = _tangents;
            mesh.RecalculateBounds();
        }

        /* `directions` are each vertex's unit direction from the body's centre. */
        private void Upload(ref Mesh mesh, ref int stitch, float[] positions, float[] normals, float[] directions)
        {
            for (int i = 0; i < _vertices.Length; i++)
            {
                _vertices[i] = new Vector3(positions[3 * i], positions[3 * i + 1], positions[3 * i + 2]);
                _normals[i] = new Vector3(normals[3 * i], normals[3 * i + 1], normals[3 * i + 2]);
                _layout.Tangent(directions[3 * i], directions[3 * i + 1], directions[3 * i + 2], normals[3 * i], normals[3 * i + 1], normals[3 * i + 2],
                    out double tx, out double ty, out double tz, out double w);
                _tangents[i] = new Vector4((float)tx, (float)ty, (float)tz, (float)w);
            }
            bool fresh = mesh == null;
            if (fresh)
            {
                mesh = new Mesh { name = "Kerbcast_PastGround", hideFlags = HideFlags.DontUnloadUnusedAsset };
                stitch = -1;
            }
            mesh.vertices = _vertices;
            mesh.normals = _normals;
            mesh.tangents = _tangents;
            mesh.uv = _uvs;
            mesh.RecalculateBounds();
        }

        private void Show(Mesh mesh, ref GameObject go, ref MeshRenderer renderer, ref int stitch, ref Material[] with, int wanted, Vector3 at, int layer, Material[] materials)
        {
            if (go == null)
            {
                go = new GameObject("Kerbcast_PastGround_Tile");
                go.transform.SetParent(_root.transform, false);
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                renderer = go.AddComponent<MeshRenderer>();
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                /* The craft's own shadow falls on it. The probes hold the live scene's surroundings. */
                renderer.receiveShadows = true;
                renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            }
            if (stitch != wanted)
            {
                /* The vertices, and so the bounds, stay as they are. */
                mesh.SetTriangles(_indices[wanted], 0, false);
                stitch = wanted;
            }
            if (!ReferenceEquals(with, materials))
            {
                renderer.sharedMaterials = materials;
                with = materials;
            }
            if (go.layer != layer) go.layer = layer;
            go.transform.localPosition = at;
            renderer.enabled = true;
        }

        private void DropViews()
        {
            for (int i = 0; i < _views.Length; i++)
            {
                var view = _views[i];
                if (view == null) continue;
                if (view.LandObject != null) UnityEngine.Object.Destroy(view.LandObject);
                if (view.SeaObject != null) UnityEngine.Object.Destroy(view.SeaObject);
                if (view.Land != null) UnityEngine.Object.Destroy(view.Land);
                if (view.Sea != null) UnityEngine.Object.Destroy(view.Sea);
                _views[i] = null;
            }
        }

        /*
         * A body's heights from PQS.GetSurfaceHeight, which runs every height
         * mod a quad's vertices go through without a quad being built. What it
         * writes is scratch: its shared vertex record and the mods' own
         * working fields, all set afresh by the next quad and by the calls
         * stock itself makes every frame. It makes no mesh, quad or collider.
         *
         * The mods that flatten or stamp a patch of ground (runways, craters
         * placed by hand) first check whether the last quad built was near
         * their patch, and outside a build that check is stale: a flattened
         * patch is missed until the sphere has built any quad, and a stamped
         * one also appears on the far side of the body. So each run of calls
         * asks as stock's city placer does, past the quad check, with the
         * sphere marked as building maps, which makes stamps check the vertex
         * instead, and puts the marks back after.
         *
         * None of it needs the sphere started. What the height mods work from
         * (noise, maps, curves, land classes) is made in OnSetup, which stock
         * runs for every body as the game loads, and nothing drops it when a
         * sphere is reset: the mods stay listed, and only quads, scatter and
         * buildings go.
         */
        private sealed class PqsHeights : IPastGroundHeights
        {
            private static readonly Func<PQS, Vector3d, bool, double> Unchecked = FindUnchecked();
            private static readonly AccessTools.FieldRef<PQSMod_FlattenAreaTangential, bool> QuadActive = FindQuadActive();
            private static readonly Action<PQS, PQS.VertexBuildData, bool> BuildHeight = Find(() =>
                (Action<PQS, PQS.VertexBuildData, bool>)Delegate.CreateDelegate(typeof(Action<PQS, PQS.VertexBuildData, bool>),
                    AccessTools.Method(typeof(PQS), "Mod_OnVertexBuildHeight", new[] { typeof(PQS.VertexBuildData), typeof(bool) })));
            private static readonly AccessTools.FieldRef<PQS, int> ModCount = Find(() => AccessTools.FieldRefAccess<PQS, int>("modCount"));
            private static readonly System.Reflection.FieldInfo RangesField = AccessTools.Field(typeof(PQSMod_TangentTextureRanges), "tangentX");

            /* A sphere's mods as last set up, null before that. The accessor itself is null when there is no such field. */
            public static readonly AccessTools.FieldRef<PQS, PQSMod[]> Mods = FindMods();

            /* What a sphere's mods need of the quads they build, null when it cannot be read. */
            public static readonly AccessTools.FieldRef<PQS, PQS.ModiferRequirements> Needs = Find(() => AccessTools.FieldRefAccess<PQS, PQS.ModiferRequirements>("modRequirements"));

            /* Whether SurfaceAt can run a sphere's mods as its quads do. */
            public static bool CanSurface => BuildHeight != null && ModCount != null && Mods != null;

            private readonly PQS _pqs;
            private readonly PQS.VertexBuildData _data = new PQS.VertexBuildData();
            private float[] _ranges;
            private PQSMod[] _listed;
            private PQSMod_FlattenAreaTangential[] _tangential;
            private bool[] _wasActive;
            private bool _wasMaps, _marked;
            /* How many of `_wasActive` are this Begin's. */
            private int _noted;

            public PqsHeights(PQS pqs)
            {
                _pqs = pqs;
                FindTangential();
            }

            private void FindTangential()
            {
                _listed = Mods != null ? Mods(_pqs) : null;
                _tangential = QuadActive != null ? _pqs.GetComponentsInChildren<PQSMod_FlattenAreaTangential>(true) : new PQSMod_FlattenAreaTangential[0];
                _wasActive = new bool[_tangential.Length];
            }

            /* Whether patches are sure to be there, or only as the last quad built left them. */
            public bool Full => Unchecked != null && QuadActive != null;

            public void Begin()
            {
                _noted = 0;
                /* Starting a sphere lists its mods afresh, with any added since. */
                if (Mods != null && !ReferenceEquals(Mods(_pqs), _listed)) FindTangential();
                _ranges = RangesField != null ? RangesField.GetValue(null) as float[] : null;
                _wasMaps = _pqs.isBuildingMaps;
                _marked = true;
                _pqs.isBuildingMaps = true;
                for (int i = 0; i < _tangential.Length; i++)
                {
                    if (_tangential[i] != null)
                    {
                        ref bool active = ref QuadActive(_tangential[i]);
                        _wasActive[i] = active;
                        active = true;
                    }
                    _noted = i + 1;
                }
            }

            public double RadiusAt(double x, double y, double z)
            {
                var dir = new Vector3d(x, y, z);
                return Unchecked != null ? Unchecked(_pqs, dir, true) : _pqs.GetSurfaceHeight(dir);
            }

            /*
             * The vertex as PQS.BuildQuad has it, on a record of its own: the
             * height mods as RadiusAt runs them, then every mod's
             * OnVertexBuild, with no quad and no scatter. Writes the colour,
             * the map coordinates, the extra UV pairs and the tangent ranges'
             * value, in that order. `vertex` counts as the tile's mesh does,
             * which is stock's order backwards.
             */
            public double SurfaceAt(double x, double y, double z, int vertex, float[] into, int at)
            {
                var d = _data;
                d.buildQuad = null;
                d.allowScatter = false;
                d.directionFromCenter = new Vector3d(x, y, z).normalized;
                d.vertHeight = _pqs.radius;
                d.vertIndex = PQS.cacheVertCount - 1 - vertex;
                BuildHeight(_pqs, d, Unchecked != null);
                double radius = d.vertHeight;
                var mods = Mods(_pqs);
                int count = Math.Min(ModCount(_pqs), mods != null ? mods.Length : 0);
                for (int i = 0; i < count; i++) mods[i].OnVertexBuild(d);
                var c = d.vertColor;
                into[at] = c.r;
                into[at + 1] = c.g;
                into[at + 2] = c.b;
                into[at + 3] = c.a;
                into[at + 4] = (float)d.u;
                into[at + 5] = (float)d.v;
                into[at + 6] = (float)d.u2;
                into[at + 7] = (float)d.v2;
                into[at + 8] = (float)d.u3;
                into[at + 9] = (float)d.v3;
                into[at + 10] = (float)d.u4;
                into[at + 11] = (float)d.v4;
                into[at + 12] = _ranges != null && d.vertIndex >= 0 && d.vertIndex < _ranges.Length ? _ranges[d.vertIndex] : 0f;
                return radius;
            }

            /* Puts back what Begin noted, however far it got. */
            public void End()
            {
                if (!_marked) return;
                _marked = false;
                _pqs.isBuildingMaps = _wasMaps;
                for (int i = 0; i < _noted; i++)
                    if (_tangential[i] != null) QuadActive(_tangential[i]) = _wasActive[i];
            }

            private static Func<PQS, Vector3d, bool, double> FindUnchecked()
            {
                try
                {
                    var method = AccessTools.Method(typeof(PQS), nameof(PQS.GetSurfaceHeight), new[] { typeof(Vector3d), typeof(bool) });
                    return method != null ? (Func<PQS, Vector3d, bool, double>)Delegate.CreateDelegate(typeof(Func<PQS, Vector3d, bool, double>), method) : null;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"{Tag} event=past-ground flattened ground may be missed, unchecked heights not found: {ex.Message}");
                    return null;
                }
            }

            /* Null, logged, when stock's build has changed shape: the near ground then keeps the scaled look. */
            private static T Find<T>(Func<T> find) where T : class
            {
                try
                {
                    return find();
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"{Tag} event=past-ground near ground keeps the scaled look, terrain build not reachable: {ex.Message}");
                    return null;
                }
            }

            private static AccessTools.FieldRef<PQS, PQSMod[]> FindMods()
            {
                try
                {
                    return AccessTools.FieldRefAccess<PQS, PQSMod[]>("mods");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"{Tag} event=past-ground height mods not listed, terrain taken as set up once it has a height limit: {ex.Message}");
                    return null;
                }
            }

            private static AccessTools.FieldRef<PQSMod_FlattenAreaTangential, bool> FindQuadActive()
            {
                try
                {
                    return AccessTools.FieldRefAccess<PQSMod_FlattenAreaTangential, bool>("quadActive");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"{Tag} event=past-ground flattened ground may be missed, quad check not found: {ex.Message}");
                    return null;
                }
            }
        }
    }
}
