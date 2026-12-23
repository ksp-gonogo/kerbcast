using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using HarmonyLib;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Kerbcast
{
    /*
     * The buildings that stand on a body (the space centre, airfields and
     * every other PQSCity and PQSCity2 site) in pictures of a recorded
     * instant. They hang from the live terrain, which a picture of the past
     * never draws, so each is copied once: its renderers, as the game shows
     * them now (upgrade level, wrecked or whole), on objects of their own
     * that share the live meshes and materials, with no colliders, switched
     * off. A camera switches on, on its own layer and round its own lens,
     * the copies its lens would see, around its local layers alone.
     *
     * A building does not move with the body, so it is drawn where it
     * stands now in the body's axes, as the ground is. A building wrecked or
     * mended within the history shows as it is now at every instant. Ground
     * scatter (rocks and trees) is built by stock per terrain quad round the
     * active craft, so it is not drawn.
     *
     * Copies are made a slice of time a frame, ahead of need, for the bodies
     * any camera's ground is on, made again when a building changes, and
     * dropped once no camera has wanted them for a while.
     */
    internal sealed class PastSites : IDisposable
    {
        private const string Tag = "[Kerbcast][SITES]";
        private const double BuildMs = 1;
        private const float DropAfterS = 10f;
        private const float CostLogSeconds = 10f;
        private static readonly AccessTools.FieldRef<PQSCity, bool> HeldOn = FindHeldOn();

        private sealed class Site
        {
            public string Name;
            public GameObject Holder;
            /* The site's origin, turn and scale in the body's axes. */
            public Vector3d Anchor;
            public Quaternion Turn;
            public Vector3 Scale;
            public double RadiusM;
            public Renderer[] Clones;
            public float[] Centres, Radii, Ranges;
            public int[] Layers;
            public int Count;
            public int Layer = -1;
        }

        /* One site in the making. */
        private sealed class Making
        {
            public Component City;
            public string Name;
            public Transform Top;
            public MeshRenderer[] Sources;
            public int Next;
            public bool HeldOff;
            public Site Site;
            public readonly Dictionary<Transform, Transform> Copies = new Dictionary<Transform, Transform>();
            public readonly Dictionary<GameObject, float> Objects = new Dictionary<GameObject, float>();
            public readonly Dictionary<GameObject, float> Switched = new Dictionary<GameObject, float>();
            public readonly List<Renderer> Clones = new List<Renderer>();
            public readonly List<float> Centres = new List<float>(), Radii = new List<float>(), Ranges = new List<float>();
            public readonly List<int> Layers = new List<int>();
            public int Hidden, Skinned, Meshless, Batched;
        }

        private sealed class BodySites
        {
            public CelestialBody Body;
            public List<Site> Ready = new List<Site>();
            public List<Site> Made;
            public Queue<Component> Cities;
            public Making Current;
            public bool Dirty = true;
            public float WantedAt;
            public double BuildMs;
            public readonly List<string> Unplaced = new List<string>();
        }

        private readonly Dictionary<CelestialBody, BodySites> _bodies = new Dictionary<CelestialBody, BodySites>();
        private readonly List<CelestialBody> _gone = new List<CelestialBody>();
        private readonly List<Renderer> _shown = new List<Renderer>();
        private readonly PastSiteNode[] _chain = new PastSiteNode[64];
        private readonly double[] _toView = new double[12];
        private int[] _picked = new int[0];
        private readonly MaterialPropertyBlock _block = new MaterialPropertyBlock();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private int _costFrame = -1, _costFrames, _costShown, _costTested;
        private double _costMs, _costMaxMs, _frameMs;
        private float _costLoggedAt;

        public PastSites()
        {
            GameEvents.OnKSCStructureCollapsed.Add(OnBuilding);
            GameEvents.OnKSCStructureRepaired.Add(OnBuilding);
            GameEvents.OnUpgradeableObjLevelChange.Add(OnLevel);
            GameEvents.OnPQSCityOrientated.Add(OnPlaced);
        }

        public void Dispose()
        {
            GameEvents.OnKSCStructureCollapsed.Remove(OnBuilding);
            GameEvents.OnKSCStructureRepaired.Remove(OnBuilding);
            GameEvents.OnUpgradeableObjLevelChange.Remove(OnLevel);
            GameEvents.OnPQSCityOrientated.Remove(OnPlaced);
            Hide();
            foreach (var b in _bodies.Values) Drop(b);
            _bodies.Clear();
        }

        /* A camera's ground is on `body`, or soon will be: its sites are made ready and kept. */
        public void Want(CelestialBody body, float realNow)
        {
            if (body == null || body.pqsController == null) return;
            if (!_bodies.TryGetValue(body, out var b)) _bodies[body] = b = new BodySites { Body = body };
            b.WantedAt = realNow;
        }

        /* False while `body`'s sites are wanted and not yet copied for the first time: a picture then would show bare ground where they stand. */
        public bool Settled(CelestialBody body) =>
            body == null || !_bodies.TryGetValue(body, out var b) || b.Ready.Count > 0 || (!b.Dirty && b.Cities == null && b.Current == null);

        /* Once a frame, outside any render: makes copies for a slice of time, and drops what nobody wants. */
        public void Tend(float realNow)
        {
            if (_bodies.Count == 0) return;
            foreach (var kv in _bodies)
                if (realNow - kv.Value.WantedAt >= DropAfterS || kv.Key == null) _gone.Add(kv.Key);
            for (int i = 0; i < _gone.Count; i++)
            {
                Drop(_bodies[_gone[i]]);
                _bodies.Remove(_gone[i]);
            }
            _gone.Clear();
            double until = _clock.Elapsed.TotalMilliseconds + BuildMs;
            foreach (var b in _bodies.Values)
            {
                if (_clock.Elapsed.TotalMilliseconds >= until) return;
                Work(b, until);
            }
        }

        /*
         * Shows `body`'s sites for one camera on `layer` until Hide, with the
         * lens at Unity's origin: `lens` is where it stands in the body's
         * axes, `turn` the body's axes in the scene, `look` the camera's turn.
         * `seen` is the layers the live camera draws.
         */
        public void Show(CelestialBody body, Vector3d lens, Quaternion turn, Quaternion look, float fovDeg, float aspect, int rows, float farM, int layer, int seen)
        {
            Hide();
            if (body == null || !_bodies.TryGetValue(body, out var b) || b.Ready.Count == 0) return;
            long t0 = Stopwatch.GetTimestamp();
            int tested = 0;
            double tanV = Math.Tan(fovDeg * Math.PI / 360.0), tanH = tanV * aspect;
            double radPerPx = 2 * tanV / Math.Max(1, rows);
            Vector3 right = look * Vector3.right, up = look * Vector3.up, ahead = look * Vector3.forward;
            QuaternionD exact = turn;
            double lensR = lens.magnitude;
            for (int s = 0; s < b.Ready.Count; s++)
            {
                var site = b.Ready[s];
                var apart = site.Anchor - lens;
                double distance = apart.magnitude;
                if (site.Count == 0 || PastSiteCull.Away(lensR, site.Anchor.magnitude, distance, body.Radius, site.RadiusM, farM, site.Ranges[0])) continue;
                var offset = exact * apart;
                var siteTurn = turn * site.Turn;
                ToView(siteTurn, site.Scale, offset, right, up, ahead);
                if (_picked.Length < site.Count) _picked = new int[site.Count];
                tested += site.Count;
                int n = PastSiteCull.Pick(site.Centres, site.Radii, site.Ranges, site.Layers, site.Count, _toView, tanH, tanV, distance, radPerPx, seen, _picked);
                if (n == 0) continue;
                if (site.Layer != layer) Relayer(site, layer);
                site.Holder.transform.SetPositionAndRotation(new Vector3((float)offset.x, (float)offset.y, (float)offset.z), siteTurn);
                for (int i = 0; i < n; i++)
                {
                    var r = site.Clones[_picked[i]];
                    if (r == null) continue;
                    r.enabled = true;
                    _shown.Add(r);
                }
            }
            Cost(Stopwatch.GetTimestamp() - t0, _shown.Count, tested);
        }

        /* Takes every copy out of sight. Safe to call at any time. */
        public void Hide()
        {
            if (_shown.Count == 0) return;
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < _shown.Count; i++)
                if (_shown[i] != null) _shown[i].enabled = false;
            _shown.Clear();
            Cost(Stopwatch.GetTimestamp() - t0, 0, 0);
        }

        private void ToView(Quaternion siteTurn, Vector3 scale, Vector3d offset, Vector3 right, Vector3 up, Vector3 ahead)
        {
            Vector3 ax = siteTurn * Vector3.right * scale.x, ay = siteTurn * Vector3.up * scale.y, az = siteTurn * Vector3.forward * scale.z;
            Row(0, right, ax, ay, az, offset);
            Row(1, up, ax, ay, az, offset);
            Row(2, ahead, ax, ay, az, offset);
        }

        private void Row(int row, Vector3 along, Vector3 ax, Vector3 ay, Vector3 az, Vector3d offset)
        {
            _toView[3 * row] = Vector3.Dot(along, ax);
            _toView[3 * row + 1] = Vector3.Dot(along, ay);
            _toView[3 * row + 2] = Vector3.Dot(along, az);
            _toView[9 + row] = along.x * offset.x + along.y * offset.y + along.z * offset.z;
        }

        private static void Relayer(Site site, int layer)
        {
            for (int i = 0; i < site.Count; i++)
                if (site.Clones[i] != null) site.Clones[i].gameObject.layer = layer;
            site.Layer = layer;
        }

        private void Work(BodySites b, double until)
        {
            if (b.Current == null && b.Cities == null)
            {
                if (!b.Dirty) return;
                b.Dirty = false;
                b.BuildMs = 0;
                b.Unplaced.Clear();
                b.Made = new List<Site>();
                b.Cities = FindCities(b.Body);
            }
            double start = _clock.Elapsed.TotalMilliseconds;
            try
            {
                while (_clock.Elapsed.TotalMilliseconds < until)
                {
                    if (b.Current == null)
                    {
                        if (b.Cities.Count == 0)
                        {
                            Finish(b);
                            return;
                        }
                        b.Current = Begin(b, b.Cities.Dequeue());
                        continue;
                    }
                    if (Step(b.Current, until))
                    {
                        var site = End(b.Body, b.Current);
                        if (site != null) b.Made.Add(site);
                        b.Current = null;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} event=past-sites body={b.Body.bodyName} copying threw, sites left as they were: {PastGroundMath.Thrown(ex)}");
                if (b.Current?.Site?.Holder != null) UnityEngine.Object.Destroy(b.Current.Site.Holder);
                if (b.Made != null) for (int i = 0; i < b.Made.Count; i++) DropSite(b.Made[i]);
                b.Made = null;
                b.Cities = null;
                b.Current = null;
            }
            finally
            {
                b.BuildMs += _clock.Elapsed.TotalMilliseconds - start;
            }
        }

        private static Queue<Component> FindCities(CelestialBody body)
        {
            var found = new Queue<Component>();
            var pqs = body.pqsController;
            if (pqs == null) return found;
            /* The sphere's own list spares a walk through all its terrain. */
            var mods = PastGround.ModsOf(pqs);
            if (mods != null)
            {
                foreach (var mod in mods)
                    if (mod is PQSCity || mod is PQSCity2) found.Enqueue(mod);
                return found;
            }
            foreach (var c in pqs.GetComponentsInChildren<PQSCity>(true)) found.Enqueue(c);
            foreach (var c in pqs.GetComponentsInChildren<PQSCity2>(true)) found.Enqueue(c);
            return found;
        }

        /* Null when the site is not to be drawn. */
        private Making Begin(BodySites b, Component city)
        {
            if (city == null || !city.gameObject.activeSelf || (city is PQSMod mod && !mod.modEnabled)) return null;
            var m = new Making { City = city, Name = city.gameObject.name, Top = city.transform };
            if (city is PQSCity one)
            {
                m.HeldOff = HeldOn != null && !HeldOn(one);
                if (one.lod != null)
                    foreach (var lod in one.lod)
                    {
                        if (lod == null) continue;
                        Note(m.Switched, lod.renderers, lod.visibleRange);
                        Note(m.Objects, lod.objects, lod.visibleRange);
                    }
            }
            else if (city is PQSCity2 two)
            {
                /* It is put on the ground once in sight, and until then stands wherever it was set up. */
                if (!two.PositioningCompleted)
                {
                    b.Unplaced.Add(two.SurfaceObjectName);
                    return null;
                }
                m.Name = two.SurfaceObjectName;
                if (two.objects != null)
                    foreach (var lod in two.objects)
                        if (lod != null) Note(m.Objects, lod.objects, lod.KeepActive ? float.PositiveInfinity : lod.visibleRange);
            }
            var pqs = b.Body.pqsController;
            if (!PoseIn(m.Top, pqs.transform, out var anchor, out var turn, out var scale)) return null;
            m.Sources = city.GetComponentsInChildren<MeshRenderer>(true);
            m.Skinned = city.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length;
            var holder = new GameObject($"Kerbcast_PastSite_{m.Name}");
            holder.transform.localScale = scale;
            m.Site = new Site { Name = m.Name, Holder = holder, Anchor = anchor, Turn = turn, Scale = scale };
            m.Copies[m.Top] = holder.transform;
            return m;
        }

        private static void Note(Dictionary<GameObject, float> into, GameObject[] objects, float range)
        {
            if (objects == null) return;
            foreach (var go in objects)
            {
                if (go == null) continue;
                into[go] = into.TryGetValue(go, out float was) ? Math.Min(was, range) : range;
            }
        }

        /* Copies renderers until `until`. True when the site is done, or was not to be drawn. */
        private bool Step(Making m, double until)
        {
            if (m == null) return true;
            while (m.Next < m.Sources.Length)
            {
                if (_clock.Elapsed.TotalMilliseconds >= until) return false;
                Copy(m, m.Sources[m.Next++]);
            }
            return true;
        }

        private void Copy(Making m, MeshRenderer source)
        {
            if (source == null) return;
            /* A batched renderer's mesh is its whole batch, placed in the batch's own space. */
            if (source.isPartOfStaticBatch)
            {
                m.Batched++;
                return;
            }
            var filter = source.GetComponent<MeshFilter>();
            var mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null)
            {
                m.Meshless++;
                return;
            }
            int count = 0;
            for (var t = source.transform; t != null && t != m.Top && count < _chain.Length; t = t.parent)
            {
                var go = t.gameObject;
                bool isObject = m.Objects.TryGetValue(go, out float objectRange);
                bool switched = m.Switched.TryGetValue(go, out float switchedRange);
                _chain[count++] = new PastSiteNode
                {
                    Active = go.activeSelf, DistanceObject = isObject, DistanceRenderers = switched,
                    Range = isObject && switched ? Math.Min(objectRange, switchedRange) : isObject ? objectRange : switched ? switchedRange : float.PositiveInfinity,
                    DirectChild = t.parent == m.Top,
                };
            }
            if (!PastSiteCull.Shown(source.enabled, _chain, count, m.HeldOff, out float range))
            {
                m.Hidden++;
                return;
            }
            var copy = new GameObject(source.gameObject.name);
            copy.transform.SetParent(CopyOf(m, source.transform.parent), false);
            Pose(source.transform, copy.transform);
            copy.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = copy.AddComponent<MeshRenderer>();
            r.enabled = false;
            r.sharedMaterials = source.sharedMaterials;
            r.shadowCastingMode = source.shadowCastingMode;
            r.receiveShadows = source.receiveShadows;
            /* The probes hold the live scene's surroundings. */
            r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            source.GetPropertyBlock(_block);
            if (!_block.isEmpty) r.SetPropertyBlock(_block);
            _block.Clear();

            var toSite = Matrix4x4.identity;
            for (var t = source.transform; t != null && t != m.Top; t = t.parent) toSite = Matrix4x4.TRS(t.localPosition, t.localRotation, t.localScale) * toSite;
            var b = mesh.bounds;
            var centre = toSite.MultiplyPoint3x4(b.center);
            float stretch = Mathf.Max(toSite.GetColumn(0).magnitude, Mathf.Max(toSite.GetColumn(1).magnitude, toSite.GetColumn(2).magnitude));
            m.Clones.Add(r);
            m.Centres.Add(centre.x);
            m.Centres.Add(centre.y);
            m.Centres.Add(centre.z);
            m.Radii.Add(b.extents.magnitude * stretch);
            m.Ranges.Add(range);
            m.Layers.Add(source.gameObject.layer);
        }

        /* The copy of `t`, made with every copy above it that is missing. */
        private static Transform CopyOf(Making m, Transform t)
        {
            if (t == null) return m.Copies[m.Top];
            if (m.Copies.TryGetValue(t, out var made)) return made;
            var parent = CopyOf(m, t.parent);
            var copy = new GameObject(t.gameObject.name).transform;
            copy.SetParent(parent, false);
            Pose(t, copy);
            m.Copies[t] = copy;
            return copy;
        }

        private static void Pose(Transform from, Transform to)
        {
            to.localPosition = from.localPosition;
            to.localRotation = from.localRotation;
            to.localScale = from.localScale;
        }

        /* The finished site, or null with nothing in it. */
        private static Site End(CelestialBody body, Making m)
        {
            if (m == null) return null;
            var site = m.Site;
            int n = m.Clones.Count;
            var ranges = m.Ranges.ToArray();
            var order = PastSiteCull.ByRange(ranges, n);
            site.Clones = new Renderer[n];
            site.Centres = new float[3 * n];
            site.Radii = new float[n];
            site.Ranges = new float[n];
            site.Layers = new int[n];
            double reach = 0;
            for (int i = 0; i < n; i++)
            {
                int k = order[i];
                site.Clones[i] = m.Clones[k];
                for (int j = 0; j < 3; j++) site.Centres[3 * i + j] = m.Centres[3 * k + j];
                site.Radii[i] = m.Radii[k];
                site.Ranges[i] = ranges[k];
                site.Layers[i] = m.Layers[k];
                double c = Math.Sqrt(m.Centres[3 * k] * (double)m.Centres[3 * k] + m.Centres[3 * k + 1] * (double)m.Centres[3 * k + 1] + m.Centres[3 * k + 2] * (double)m.Centres[3 * k + 2]);
                reach = Math.Max(reach, c + m.Radii[k]);
            }
            site.Count = n;
            site.RadiusM = reach * Math.Max(site.Scale.x, Math.Max(site.Scale.y, site.Scale.z));
            Say(body, m, site);
            if (n > 0) return site;
            UnityEngine.Object.Destroy(site.Holder);
            return null;
        }

        private static void Say(CelestialBody body, Making m, Site site)
        {
            var inv = CultureInfo.InvariantCulture;
            string gap;
            try
            {
                double ground = PastGround.SurfaceRadius(body.pqsController, site.Anchor);
                gap = (site.Anchor.magnitude - ground).ToString("F2", inv);
            }
            catch (Exception ex)
            {
                gap = $"unread why=\"{PastGroundMath.Thrown(ex)}\"";
            }
            Debug.Log($"{Tag} event=past-site body={body.bodyName} name={m.Name} kind={(m.City is PQSCity ? "PQSCity" : "PQSCity2")} drawn={site.Count} "
                + $"switchedOff={m.Hidden} skinned={m.Skinned} meshless={m.Meshless} batched={m.Batched} radiusM={site.RadiusM.ToString("F0", inv)} "
                + $"originAboveGroundM={gap} heldOff={m.HeldOff}");
        }

        private void Finish(BodySites b)
        {
            for (int i = 0; i < b.Ready.Count; i++) DropSite(b.Ready[i]);
            b.Ready = b.Made ?? new List<Site>();
            b.Made = null;
            b.Cities = null;
            int renderers = 0;
            for (int i = 0; i < b.Ready.Count; i++) renderers += b.Ready[i].Count;
            var pqs = b.Body.pqsController;
            float apartDeg = pqs != null && b.Body.bodyTransform != null ? Quaternion.Angle(pqs.transform.rotation, b.Body.bodyTransform.rotation) : float.NaN;
            Debug.Log($"{Tag} event=past-sites body={b.Body.bodyName} state=ready sites={b.Ready.Count} renderers={renderers} "
                + $"buildMs={b.BuildMs.ToString("F1", CultureInfo.InvariantCulture)} terrainTurnedFromBodyDeg={apartDeg.ToString("F3", CultureInfo.InvariantCulture)}"
                + (b.Unplaced.Count > 0 ? $" notYetOnGround=\"{string.Join(",", b.Unplaced)}\"" : ""));
        }

        /*
         * Where `t` stands in `top`'s axes, from the local poses between them,
         * so precision does not hang on how far the scene's origin is. False
         * when `top` is not above it.
         */
        private static bool PoseIn(Transform t, Transform top, out Vector3d position, out Quaternion turn, out Vector3 scale)
        {
            position = Vector3d.zero;
            turn = Quaternion.identity;
            scale = Vector3.one;
            for (var x = t; x != top; x = x.parent)
            {
                if (x == null) return false;
                var s = x.localScale;
                QuaternionD q = x.localRotation;
                position = (Vector3d)x.localPosition + q * new Vector3d(position.x * s.x, position.y * s.y, position.z * s.z);
                turn = x.localRotation * turn;
            }
            scale = t.lossyScale;
            var above = top.lossyScale;
            scale = new Vector3(scale.x / above.x, scale.y / above.y, scale.z / above.z);
            return true;
        }

        private void Cost(long ticks, int shown, int tested)
        {
            double ms = ticks * 1000.0 / Stopwatch.Frequency;
            int frame = Time.frameCount;
            if (frame != _costFrame)
            {
                if (_costFrame >= 0)
                {
                    _costFrames++;
                    _costMs += _frameMs;
                    if (_frameMs > _costMaxMs) _costMaxMs = _frameMs;
                }
                _costFrame = frame;
                _frameMs = 0;
                float now = Time.realtimeSinceStartup;
                if (_costFrames > 0 && now - _costLoggedAt >= CostLogSeconds)
                {
                    var inv = CultureInfo.InvariantCulture;
                    Debug.Log($"{Tag} event=past-sites-cost frames={_costFrames} meanMs={(_costMs / _costFrames).ToString("F4", inv)} "
                        + $"maxMs={_costMaxMs.ToString("F4", inv)} drawn/frame={((double)_costShown / _costFrames).ToString("F1", inv)} "
                        + $"tested/frame={((double)_costTested / _costFrames).ToString("F1", inv)}");
                    _costLoggedAt = now;
                    _costFrames = _costShown = _costTested = 0;
                    _costMs = _costMaxMs = 0;
                }
            }
            _frameMs += ms;
            _costShown += shown;
            _costTested += tested;
        }

        private void OnBuilding(DestructibleBuilding building) => Changed();

        private void OnLevel(Upgradeables.UpgradeableObject facility, int level) => Changed();

        /* A site left out for not being on the ground yet has been put there. */
        private void OnPlaced(CelestialBody body, string name)
        {
            if (body != null && _bodies.TryGetValue(body, out var b) && b.Unplaced.Contains(name)) b.Dirty = true;
        }

        /* Copies every body's sites again, keeping the old ones on show meanwhile. */
        private void Changed()
        {
            foreach (var b in _bodies.Values) b.Dirty = true;
        }

        private void Drop(BodySites b)
        {
            if (b.Current?.Site?.Holder != null) UnityEngine.Object.Destroy(b.Current.Site.Holder);
            b.Current = null;
            if (b.Made != null) for (int i = 0; i < b.Made.Count; i++) DropSite(b.Made[i]);
            for (int i = 0; i < b.Ready.Count; i++) DropSite(b.Ready[i]);
            b.Ready.Clear();
        }

        /* Only between renders, so none of its copies is on show. */
        private static void DropSite(Site site)
        {
            if (site.Holder == null) return;
            UnityEngine.Object.Destroy(site.Holder);
            site.Holder = null;
        }

        private static AccessTools.FieldRef<PQSCity, bool> FindHeldOn()
        {
            try
            {
                return AccessTools.FieldRefAccess<PQSCity, bool>("transformsActive");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} event=past-sites a site's switched-off children are taken as its buildings' state: {ex.Message}");
                return null;
            }
        }
    }
}
