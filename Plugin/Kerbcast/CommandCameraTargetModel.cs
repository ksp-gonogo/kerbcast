using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kerbcast
{
    /* A physics-free stand-in for an unloaded craft: each part's prefab model,
       renderers only, posed from the save, or from the light-time history's
       parts at the craft's past instant, and placed in local space at the
       craft's propagated position. Local space so the rig's existing clip
       planning, the scene sunlight and every local-layer effect (haze, clouds)
       treat it exactly like a loaded craft at range. Its renderers are switched
       on only around the command camera's local-layer renders.

       Known gaps: procedural meshes built at runtime (fairings) are absent,
       texture switches of other mods show the prefab default, and of moving
       parts only those PartStates covers are posed. */
    internal sealed class CommandCameraTargetModel : IDisposable
    {
        private const string Tag = "[Kerbcast][CMDCAM]";

        private readonly GameObject _root;
        private readonly List<Renderer> _renderers = new List<Renderer>();
        private readonly List<ModelRenderHook> _hooks = new List<ModelRenderHook>();
        /* A history-built model's part nodes by part id, kept across changes of its parts. */
        private readonly Dictionary<uint, Transform> _nodes = new Dictionary<uint, Transform>();
        private bool _show;
        /* What the parts can look like, and the stretch of the history shown now. */
        private readonly List<PartPose> _poses = new List<PartPose>();
        /* Whether any part carries a lamp, and the layer the model was last moved to, -1 while it stands on its own. */
        private bool _shines;
        private int _layer = -1;
        private PartStateHistory _states;
        private int _statesVersion;
        private double _statesFrom, _statesUntil;
        /* The save whose part states a model from the save shows. */
        private ProtoVessel _saved;
        /* The meshes of the parts with poses, measured again when one changes, and the reach of all the others. */
        private readonly List<MeshFilter> _posedMeshes = new List<MeshFilter>();
        private readonly HashSet<Transform> _posedNodes = new HashSet<Transform>();
        private double _stillRadius;

        private struct Moved
        {
            public Renderer Renderer;
            public int Layer;
            public UnityEngine.Rendering.ReflectionProbeUsage Probes;
        }

        private readonly List<Moved> _moved = new List<Moved>();

        /* True while the craft is under a pixel: only the sub-pixel camera
           draws it, the frame's own layers do not. */
        internal bool SubpixelMode { get; set; }

        /* A layer nothing else draws, to draw the model on out of the Sun's light while it is in a body's shadow; -1 draws it in the scene's light. */
        internal int ShadeLayer { get; set; } = -1;
        private Camera _shadeCamera;
        private int _shadeCameraMask;
        private Light _shadeSun;
        private int _shadeSunMask;
        /* PastPlumes holds this model's plumes for the frame, shown around each of its renders. */
        internal bool Plumes { get; set; }
        private bool _plumesShown;

        public uint PersistentId { get; }
        /* The history's parts it shows; null when built from the save. */
        public Composition Parts { get; private set; }
        /* Bounding radius from renderer bounds, for framing: about the root
           for a model from the save, about the centre of mass for one from the
           history, which is the point it is placed by. */
        public double Radius { get; private set; }

        private CommandCameraTargetModel(ProtoVessel pv, uint flightId, out int parts, out int skipped)
        {
            PersistentId = pv.persistentId;
            _root = Begin(flightId);
            parts = 0;
            skipped = 0;
            foreach (var pps in pv.protoPartSnapshots)
            {
                if (pps != null && AddPart(pps.persistentId, pps.partInfo, pps.partName,
                        new Vector3((float)pps.position.x, (float)pps.position.y, (float)pps.position.z), pps.rotation) != null) parts++;
                else skipped++;
            }
            Finish();
            ShowStates(pv);
        }

        private CommandCameraTargetModel(uint pid, Composition composition, uint flightId, out int parts, out int skipped)
        {
            PersistentId = pid;
            Parts = composition;
            _root = Begin(flightId);
            parts = 0;
            skipped = 0;
            foreach (var p in composition.Parts)
            {
                if (AddRecord(p)) parts++;
                else skipped++;
            }
            Finish();
            Radius = MeasureRadius(ComOf(composition));
        }

        private bool AddRecord(in PartRecord p)
        {
            var info = p.Name != null ? PartLoader.getPartInfoByName(p.Name) : null;
            var node = AddPart(p.Pid, info, p.Name, new Vector3(p.Px, p.Py, p.Pz), new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw));
            if (node == null) return false;
            _nodes[p.Pid] = node;
            return true;
        }

        /* The parts as the history has them at `ut`, for craft `pid` then. Costs one lookup while nothing in it moves. */
        public void ShowStates(uint pid, double ut)
        {
            if (_root == null) return;
            var states = LightHistoryHost.History.TrackFor(pid, ut)?.States;
            if (states == null || (_poses.Count == 0 && states.HeatParts.Count == 0 && _glows.Count == 0)) return;
            if (ReferenceEquals(states, _states) && states.Version == _statesVersion && ut >= _statesFrom && ut < _statesUntil) return;
            _states = states;
            _statesVersion = states.Version;
            _statesFrom = double.NegativeInfinity;
            _statesUntil = double.PositiveInfinity;
            bool changed = false;
            for (int i = 0; i < _poses.Count; i++)
            {
                var pose = _poses[i];
                double from = double.NegativeInfinity;
                if (pose.Suspends)
                {
                    if (TryPlace(states, pose, ut, ref from, out var at)) changed |= pose.Place(at);
                    _statesFrom = Math.Max(_statesFrom, from);
                    continue;
                }
                if (pose.Moves)
                {
                    if (TryServo(states, pose, ut, ref from, out var at, out var turn)) changed |= pose.Move(at, turn);
                    _statesFrom = Math.Max(_statesFrom, from);
                    continue;
                }
                if (pose.Fairs) changed |= ShowFairing(states, pose, ut);
                if (pose.Stretches)
                {
                    if (TryStretch(states, pose, ut, ref from, out float height, out var turn)) changed |= pose.Stretch(height, turn);
                    _statesFrom = Math.Max(_statesFrom, from);
                    from = double.NegativeInfinity;
                }
                if (!states.TryRead(pose.Part, pose.Module.Index, StateChannel.Look, ut, out float value, ref from, ref _statesUntil)) continue;
                _statesFrom = Math.Max(_statesFrom, from);
                changed |= pose.Show(value);
                if (pose.Shines)
                {
                    changed |= pose.Shine(new Color(Read(states, pose, StateChannel.LightR, ut, LightLook.DefaultChannel),
                            Read(states, pose, StateChannel.LightG, ut, LightLook.DefaultChannel), Read(states, pose, StateChannel.LightB, ut, LightLook.DefaultChannel)),
                        Read(states, pose, StateChannel.LightTurn, ut, 0f), Read(states, pose, StateChannel.LightPitch, ut, 0f));
                    continue;
                }
                if (pose.FollowsSun)
                {
                    pose.NoteOpen(states, value, from);
                    double turnFrom = double.NegativeInfinity;
                    bool turnRead = TryPanelTurn(states, pose, ut, ref turnFrom, out var turned);
                    pose.NoteRecordedTurn(turnRead && states.RecordedBy(pose.Part, pose.Module.Index, StateChannel.PanelTurnX, ut) ? turned : (Quaternion?)null);
                    _statesFrom = Math.Max(_statesFrom, turnFrom);
                }
                if (pose.Module.Kind != PartStateKind.Chute) continue;
                from = double.NegativeInfinity;
                pose.Lean(states.TryRead(pose.Part, pose.Module.Index, StateChannel.ChuteSpread, ut, out float most, ref from, ref _statesUntil) ? most : 0);
                _statesFrom = Math.Max(_statesFrom, from);
            }
            if (changed) DressFairings();
            if (changed) Settle();
            if (changed && Parts != null) Radius = Math.Max(_stillRadius, Reach(_posedMeshes, ComOf(Parts)));
            ShowHeat(states, ut);
        }

        private static readonly int TemperatureColorId = Shader.PropertyToID("_TemperatureColor");
        private static readonly int RimColorId = Shader.PropertyToID("_RimColor");
        private static readonly int RimFalloffId = Shader.PropertyToID("_RimFalloff");
        /* The rim's falloff a part's highlight sets (Part.CreateRendererLists). */
        private const float RimFalloff = 2f;
        private const float HeatLogEveryS = 5f;
        private static MaterialPropertyBlock s_heatBlock;

        /* A part's renderers that take the game's glow with heat, and the heat and rim last put on them. */
        private sealed class Glow
        {
            public Renderer[] Renderers;
            public float AlphaScale;
            public float EdgeThreshold;
            public float Shown = float.NaN;
            public float Edge = float.NaN;
        }

        private readonly Dictionary<uint, Glow> _glows = new Dictionary<uint, Glow>();
        private readonly List<uint> _cooled = new List<uint>();
        private float _heatLogAt;

        /*
         * Each part's glow with heat at `ut`, coloured as the game colours a
         * part at that skin temperature (Part.Update), and its overheating rim
         * as the game's temperature gauge rims it. Only the parts the history
         * has a heat for are looked at.
         */
        private void ShowHeat(PartStateHistory states, double ut)
        {
            foreach (uint part in states.HeatParts)
            {
                double from = double.NegativeInfinity;
                bool hasHeat = states.TryRead(part, 0, StateChannel.SkinHeat, ut, out float heat, ref from, ref _statesUntil);
                if (hasHeat) _statesFrom = Math.Max(_statesFrom, from);
                from = double.NegativeInfinity;
                bool hasEdge = states.TryRead(part, 0, StateChannel.HeatEdge, ut, out float edge, ref from, ref _statesUntil);
                if (hasEdge) _statesFrom = Math.Max(_statesFrom, from);
                if (!hasHeat && !hasEdge) continue;
                if (!_glows.TryGetValue(part, out var glow)) _glows[part] = glow = GlowOf(part);
                if (glow == null) continue;
                bool was = Lit(glow);
                bool rimmed = glow.Edge > 0f;
                bool changed = (hasHeat && Heat(glow, heat)) | (hasEdge && Rim(glow, edge));
                if (!changed) continue;
                Apply(glow);
                LogHeat(part, glow, ut, was != Lit(glow) || rimmed != glow.Edge > 0f);
            }
            /* A part whose record of heat has gone, as on a rewind, is drawn as it was built. */
            _cooled.Clear();
            foreach (var kv in _glows)
                if (!states.HeatParts.Contains(kv.Key)) _cooled.Add(kv.Key);
            foreach (uint part in _cooled)
            {
                var glow = _glows[part];
                _glows.Remove(part);
                if (glow == null) continue;
                bool shown = !float.IsNaN(glow.Shown) | !float.IsNaN(glow.Edge);
                Heat(glow, 0f);
                Rim(glow, 0f);
                if (shown) Apply(glow);
            }
        }

        private static bool Lit(Glow glow) => glow.Shown > 0f || glow.Edge > 0f;

        private Glow GlowOf(uint part)
        {
            var node = NodeOf(part);
            var name = node != null ? node.name : null;
            var prefab = name != null ? PartLoader.getPartInfoByName(name)?.partPrefab : null;
            if (prefab == null) return null;
            var found = new List<Renderer>();
            foreach (var r in node.GetComponentsInChildren<Renderer>(true))
            {
                if (r is ParticleSystemRenderer) continue;
                foreach (var m in r.sharedMaterials)
                    if (m != null && m.HasProperty(TemperatureColorId))
                    {
                        found.Add(r);
                        break;
                    }
            }
            return found.Count > 0
                ? new Glow
                {
                    Renderers = found.ToArray(),
                    AlphaScale = prefab.blackBodyRadiationAlphaMult,
                    EdgeThreshold = PhysicsGlobals.TemperatureGaugeHighlightThreshold * prefab.edgeHighlightThresholdMult,
                }
                : null;
        }

        private static bool Heat(Glow glow, float heat)
        {
            if (glow.Shown == heat) return false;
            glow.Shown = heat;
            return true;
        }

        private static bool Rim(Glow glow, float edge)
        {
            if (glow.Edge == edge) return false;
            glow.Edge = edge;
            return true;
        }

        private static Color GlowColour(Glow glow, float heat)
        {
            var colour = PhysicsGlobals.BlackBodyRadiation.Evaluate(heat);
            colour.a *= PhysicsGlobals.BlackBodyRadiationAlphaMult * glow.AlphaScale;
            return colour;
        }

        private static Color RimColour(Glow glow, float edge)
        {
            HeatEdge.Rim(edge, glow.EdgeThreshold, Highlighting.Highlighter.HighlighterLimit, out float r, out float g, out float b, out float a);
            return new Color(r, g, b, a);
        }

        /* Puts the heat and rim last worked out on the part's renderers, as the part's own property block carries both in the game. */
        private static void Apply(Glow glow)
        {
            if (s_heatBlock == null) s_heatBlock = new MaterialPropertyBlock();
            bool heat = !float.IsNaN(glow.Shown), rim = !float.IsNaN(glow.Edge);
            var colour = heat ? GlowColour(glow, glow.Shown) : default;
            var rimColour = rim ? RimColour(glow, glow.Edge) : default;
            foreach (var r in glow.Renderers)
            {
                if (r == null) continue;
                r.GetPropertyBlock(s_heatBlock);
                if (heat) s_heatBlock.SetColor(TemperatureColorId, colour);
                if (rim)
                {
                    s_heatBlock.SetColor(RimColorId, rimColour);
                    s_heatBlock.SetFloat(RimFalloffId, RimFalloff);
                }
                r.SetPropertyBlock(s_heatBlock);
            }
        }

        /* What a past view draws a part's heat from, on each change of whether it glows or is rimmed and at most every few seconds between. */
        private void LogHeat(uint part, Glow glow, double ut, bool turned)
        {
            float now = Time.realtimeSinceStartup;
            if (!turned && now < _heatLogAt) return;
            _heatLogAt = now + HeatLogEveryS;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            float heat = float.IsNaN(glow.Shown) ? 0f : glow.Shown;
            float edge = float.IsNaN(glow.Edge) ? 0f : glow.Edge;
            float from = PhysicsGlobals.BlackBodyRadiationMin, to = PhysicsGlobals.BlackBodyRadiationMax;
            string skin = heat > 0f ? (from + heat * (to - from)).ToString("F0", inv) : "cool";
            Debug.Log($"[Kerbcast][PICTURE] event=past-heat craft={PersistentId} part={part} ut={ut.ToString("F2", inv)} heat={heat.ToString("F4", inv)} skinK={skin} "
                + $"glow={Show(GlowColour(glow, heat))} edge={edge.ToString("F3", inv)} edgeFrom={glow.EdgeThreshold.ToString("F3", inv)} "
                + $"rim={Show(RimColour(glow, edge))} rimFalloff={RimFalloff.ToString("F1", inv)} renderers={glow.Renderers.Length}");
        }

        private static string Show(Color c)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return $"{c.r.ToString("F3", inv)},{c.g.ToString("F3", inv)},{c.b.ToString("F3", inv)},{c.a.ToString("F3", inv)}";
        }

        /* One of a pose's channels at `ut`, or `otherwise` when it has none, narrowing the span the shown states hold for. */
        private float Read(PartStateHistory states, PartPose pose, StateChannel channel, double ut, float otherwise)
        {
            double from = double.NegativeInfinity;
            if (!states.TryRead(pose.Part, pose.Module.Index, channel, ut, out float value, ref from, ref _statesUntil)) return otherwise;
            _statesFrom = Math.Max(_statesFrom, from);
            return value;
        }

        private bool TryPlace(PartStateHistory states, PartPose pose, double ut, ref double from, out Vector3 at)
        {
            at = default;
            byte m = pose.Module.Index;
            return states.TryRead(pose.Part, m, StateChannel.SuspensionX, ut, out at.x, ref from, ref _statesUntil)
                && states.TryRead(pose.Part, m, StateChannel.SuspensionY, ut, out at.y, ref from, ref _statesUntil)
                && states.TryRead(pose.Part, m, StateChannel.SuspensionZ, ut, out at.z, ref from, ref _statesUntil);
        }

        private bool TryServo(PartStateHistory states, PartPose pose, double ut, ref double from, out Vector3 at, out Quaternion turn)
        {
            at = default;
            turn = Quaternion.identity;
            float x = 0, y = 0, z = 0;
            byte m = pose.Module.Index;
            if (!states.TryRead(pose.Part, m, StateChannel.MovingX, ut, out at.x, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.MovingY, ut, out at.y, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.MovingZ, ut, out at.z, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.MovingTurnX, ut, out x, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.MovingTurnY, ut, out y, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.MovingTurnZ, ut, out z, ref from, ref _statesUntil)
                || !ClampLook.TryTurn(ref x, ref y, ref z, out float w)) return false;
            turn = new Quaternion(x, y, z, w);
            return true;
        }

        /* A Sun-following pivot's recorded rotation at `ut`, read back from its first record before it. */
        private bool TryPanelTurn(PartStateHistory states, PartPose pose, double ut, ref double from, out Quaternion turn)
        {
            turn = Quaternion.identity;
            float x = 0, y = 0, z = 0;
            byte m = pose.Module.Index;
            if (!states.TryRead(pose.Part, m, StateChannel.PanelTurnX, ut, out x, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.PanelTurnY, ut, out y, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.PanelTurnZ, ut, out z, ref from, ref _statesUntil)
                || !ClampLook.TryTurn(ref x, ref y, ref z, out float w)) return false;
            turn = new Quaternion(x, y, z, w);
            return true;
        }

        private readonly float[] _heights = new float[FairingLook.MaxSections];
        private readonly float[] _radii = new float[FairingLook.MaxSections];

        /* A fairing's shell as the history has its shape at `ut`, built again only when the shape changed. True when it was. */
        private bool ShowFairing(PartStateHistory states, PartPose pose, double ut)
        {
            float sides = Read(states, pose, StateChannel.FairingSides, ut, float.NaN);
            int count = FairingLook.Kept((int)Read(states, pose, StateChannel.FairingSections, ut, 0f));
            for (int i = 0; i < count; i++)
            {
                _heights[i] = Read(states, pose, FairingLook.Height(i), ut, float.NaN);
                _radii[i] = Read(states, pose, FairingLook.Radius(i), ut, float.NaN);
                if (float.IsNaN(_heights[i]) || float.IsNaN(_radii[i])) return false;
            }
            return BuildFairing(pose, sides, count);
        }

        private bool BuildFairing(PartPose pose, float sides, int count)
        {
            if (!pose.Fairing(sides, count, _heights, _radii)) return false;
            TakeIn(pose.Panels);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Debug.Log($"[Kerbcast][PICTURE] event=fairing-built craft={PersistentId} part={pose.Part} sides={sides.ToString("F0", inv)} sections={count} "
                + $"height={(count > 0 ? _heights[count - 1] : 0f).ToString("F2", inv)} panels={pose.Panels.Count} standing={!float.IsNaN(pose.Shown) && FairingLook.IsStanding(pose.Shown)}");
            return true;
        }

        /* Panels built after the model was finished: hidden like the rest until the model is shown, moved with the rest if it is moved now, and measured. */
        private void TakeIn(List<GameObject> panels)
        {
            _renderers.RemoveAll(r => r == null);
            foreach (var go in panels)
            {
                var r = go != null ? go.GetComponent<MeshRenderer>() : null;
                if (r == null) continue;
                r.enabled = false;
                if (_layer >= 0)
                {
                    _moved.Add(new Moved { Renderer = r, Layer = go.layer, Probes = r.reflectionProbeUsage });
                    go.layer = _layer;
                    r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                }
                _renderers.Add(r);
            }
            Radius = MeasureRadius(Parts != null ? ComOf(Parts) : Vector3.zero);
        }

        /* A fairing's panels wear the variant chosen on their part, which another pose of the same part shows. */
        private void DressFairings()
        {
            for (int i = 0; i < _poses.Count; i++)
            {
                var fairing = _poses[i];
                if (!fairing.Fairs) continue;
                for (int j = 0; j < _poses.Count; j++)
                {
                    var v = _poses[j];
                    if (v.Part != fairing.Part || v.Module.Kind != PartStateKind.Variant) continue;
                    fairing.DressFairing(float.IsNaN(v.Shown) ? -1 : (int)v.Shown, (ModulePartVariants)v.Module.Prefab);
                    break;
                }
            }
        }

        private bool TryStretch(PartStateHistory states, PartPose pose, double ut, ref double from, out float height, out Quaternion turn)
        {
            turn = Quaternion.identity;
            float x = 0, y = 0, z = 0;
            byte m = pose.Module.Index;
            if (!states.TryRead(pose.Part, m, StateChannel.ClampHeight, ut, out height, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.ClampTurnX, ut, out x, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.ClampTurnY, ut, out y, ref from, ref _statesUntil)
                || !states.TryRead(pose.Part, m, StateChannel.ClampTurnZ, ut, out z, ref from, ref _statesUntil)
                || !ClampLook.TryTurn(ref x, ref y, ref z, out float w)) return false;
            turn = new Quaternion(x, y, z, w);
            return true;
        }

        /*
         * Once every clip and variant is posed: a leg's deploy clip moves the
         * part its suspension holds, and a variant can show a shroud that
         * was taken off.
         */
        private void Settle()
        {
            for (int i = 0; i < _poses.Count; i++)
                if (_poses[i].Settles) _poses[i].Settle();
        }

        /* Turns the panels that follow the Sun as they stood at `ut`, once the model is placed; `sun` is the way to it in world axes. */
        public void FaceSun(Vector3 sun, double ut)
        {
            for (int i = 0; i < _poses.Count; i++)
                if (_poses[i].FollowsSun) _poses[i].Turn(sun, ut);
        }

        /*
         * Turns open parachutes into the air each one's part moved through,
         * as slowly as the game turns them (ChuteLook.TryCanopyFacing), worked
         * out from craft `pid`'s recorded motion and turn up to `ut`, once the
         * model is placed.
         */
        public void FaceAir(uint pid, double ut)
        {
            if (_root == null) return;
            int i = 0;
            while (i < _poses.Count && !_poses[i].ShowsCanopy) i++;
            if (i == _poses.Count) return;
            var ring = LightHistoryHost.History;
            if (!ring.TryMotionAt(pid, ut, out var s)) return;
            var spin = ring.SpinOf(s.Body).Rate;
            var root = _root.transform;
            var com = Parts != null ? ComOf(Parts) : Vector3.zero;
            for (; i < _poses.Count; i++)
            {
                var pose = _poses[i];
                if (!pose.ShowsCanopy) continue;
                var offset = root.InverseTransformPoint(pose.Anchor) - com;
                if (!ChuteLook.TryCanopyFacing(ring, pid, ut, spin, new DVec3(offset.x, offset.y, offset.z), out var air)) continue;
                pose.FaceAir(root.TransformDirection(new Vector3((float)air.X, (float)air.Y, (float)air.Z)), root.TransformPoint(com));
            }
        }

        /* The parts as a save has them; read again only from a newer save. */
        public void ShowStates(ProtoVessel saved)
        {
            if (saved?.protoPartSnapshots == null || ReferenceEquals(saved, _saved) || _root == null) return;
            bool first = _saved == null, changed = false;
            _saved = saved;
            int from = 0;
            foreach (var pps in saved.protoPartSnapshots)
            {
                if (pps == null) continue;
                /* The poses are in the order of the parts they were built from. */
                int at = from;
                while (at < _poses.Count && _poses[at].Part != pps.persistentId) at++;
                if (at == _poses.Count) continue;
                for (; at < _poses.Count && _poses[at].Part == pps.persistentId; at++)
                {
                    var pose = _poses[at];
                    if (pose.Suspends) { if (PartStates.TryPlace(pose.Module, pps, out var place)) changed |= pose.Place(place); }
                    else if (pose.Fairs)
                    {
                        if (!PartStates.TryFairing(pose.Module, pps, out bool standing, out float sides, out var sections)) continue;
                        int count = FairingLook.Kept(sections.Count);
                        for (int i = 0; i < count; i++)
                        {
                            _heights[i] = sections[i].h;
                            _radii[i] = sections[i].r;
                        }
                        changed |= pose.Show(FairingLook.Of(standing, count));
                        changed |= BuildFairing(pose, sides, count);
                    }
                    else if (pose.Moves) { if (PartStates.TryServo(pose.Module, pps, out var servoAt, out var servoTurn)) changed |= pose.Move(servoAt, servoTurn); }
                    else
                    {
                        if (pose.Stretches && PartStates.TryStretch(pose.Module, pps, out float height, out var turn)) changed |= pose.Stretch(height, turn);
                        if (PartStates.TryLook(pose.Module, pps, out float value)) changed |= pose.Show(value);
                        if (pose.Shines && PartStates.TryLamp(pose.Module, pps, out bool on, out var colour, out float headTurn, out float headPitch))
                        {
                            changed |= pose.Show(LightLook.Of(on));
                            changed |= pose.Shine(colour, headTurn, headPitch);
                        }
                    }
                }
                from = at;
            }
            if (changed) DressFairings();
            if (changed) Settle();
            if (first || changed) Radius = MeasureRadius(Vector3.zero);
        }

        /* What every part's node hangs from, placed and scaled with the model. */
        internal Transform Root => _root != null ? _root.transform : null;

        /* The node a part the history had hangs from, its model the only child; null for one with no model. */
        internal Transform NodeOf(uint part) => _nodes.TryGetValue(part, out var node) ? node : null;

        private static Vector3 ComOf(Composition c) => new Vector3(c.ComX, c.ComY, c.ComZ);

        /*
         * A history-built model of the same craft shown with another set of
         * parts: only the parts that came are built, those that went are
         * switched off, and every kept part is posed afresh, so a staging or a
         * crash does not rebuild the whole craft. False for a model from the
         * save, which is rebuilt instead.
         */
        public bool Update(Composition composition, out int added, out int removed)
        {
            added = removed = 0;
            if (Parts == null || composition?.Parts == null || _root == null) return false;
            _keep.Clear();
            bool woke = _root.activeSelf;
            _root.SetActive(false);
            foreach (var p in composition.Parts)
            {
                _keep.Add(p.Pid);
                if (_nodes.TryGetValue(p.Pid, out var node))
                {
                    if (!node.gameObject.activeSelf) node.gameObject.SetActive(true);
                    node.localPosition = new Vector3(p.Px, p.Py, p.Pz);
                    node.localRotation = new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw);
                }
                else if (AddRecord(p)) added++;
            }
            foreach (var kv in _nodes)
            {
                if (_keep.Contains(kv.Key) || !kv.Value.gameObject.activeSelf) continue;
                kv.Value.gameObject.SetActive(false);
                removed++;
            }
            Parts = composition;
            _states = null;
            Finish();
            if (!woke) _root.SetActive(false);
            Radius = MeasureRadius(ComOf(composition));
            return true;
        }

        private readonly HashSet<uint> _keep = new HashSet<uint>();

        /* Built inactive so nothing on the clones wakes before it is stripped. */
        private static GameObject Begin(uint flightId)
        {
            var root = new GameObject($"Kerbcast_{flightId}_TargetModel");
            root.SetActive(false);
            return root;
        }

        /* One part's prefab model at its pose about the root part; null when it has none. Called with the root inactive. */
        private Transform AddPart(uint pid, AvailablePart info, string name, Vector3 position, Quaternion rotation)
        {
            var prefab = info?.partPrefab;
            var model = prefab != null ? prefab.transform.Find("model") : null;
            if (model == null) return null;
            var node = new GameObject(name ?? "part").transform;
            node.SetParent(_root.transform, false);
            node.localPosition = position;
            node.localRotation = rotation;
            var clone = UnityEngine.Object.Instantiate(model.gameObject, node, false);
            clone.transform.localPosition = model.localPosition;
            clone.transform.localRotation = model.localRotation;
            clone.transform.localScale = model.localScale;
            int before = _poses.Count;
            PartStates.AddPoses(info, pid, clone, _poses);
            if (_poses.Count > before) _posedNodes.Add(node);
            for (int i = before; i < _poses.Count; i++) _shines |= _poses[i].Shines;
            Strip(clone);
            return node;
        }

        private void Finish()
        {
            _root.GetComponentsInChildren(true, _renderers);
            for (int i = 0; i < _renderers.Count; i++) _renderers[i].enabled = false;
            _root.SetActive(true);
        }

        /* Null when the craft has no buildable parts. */
        public static CommandCameraTargetModel Build(ProtoVessel pv, uint flightId, Camera[] layers)
        {
            if (pv == null || pv.protoPartSnapshots == null || pv.protoPartSnapshots.Count == 0) return null;
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var m = new CommandCameraTargetModel(pv, flightId, out int parts, out int skipped);
            return Hook(m, layers, flightId, parts, skipped, t0, $"vessel='{pv.vesselName}'");
        }

        /* The craft `pid` as the history holds its parts at one instant: a
           craft KSP no longer has, or one whose parts have changed since. Null
           when none of its parts can be built. */
        public static CommandCameraTargetModel Build(uint pid, Composition composition, uint flightId, Camera[] layers)
        {
            if (composition?.Parts == null || composition.Parts.Length == 0) return null;
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var m = new CommandCameraTargetModel(pid, composition, flightId, out int parts, out int skipped);
            return Hook(m, layers, flightId, parts, skipped, t0, $"history pid={pid} partsUt={composition.Ut:F1}");
        }

        private static CommandCameraTargetModel Hook(CommandCameraTargetModel m, Camera[] layers, uint flightId, int parts, int skipped,
            long t0, string what)
        {
            if (m._renderers.Count == 0)
            {
                m.Dispose();
                Debug.LogWarning($"{Tag} cam={flightId} target model not built: no renderers ({parts} parts, {skipped} without a model)");
                return null;
            }
            foreach (var cam in layers)
            {
                if (cam == null) continue;
                var hook = cam.gameObject.AddComponent<ModelRenderHook>();
                hook.Model = m;
                m._hooks.Add(hook);
            }
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Debug.Log($"{Tag} cam={flightId} target model built: {what} parts={parts} skipped={skipped} "
                + $"renderers={m._renderers.Count} radius={m.Radius:F1}m buildMs={ms:F1} hooks={m._hooks.Count} posed={m._poses.Count}");
            return m;
        }

        /* `scale` below 1 shrinks the model about its root for a proxy stand-in
           closer than the craft really is. */
        public void Place(bool show, DVec3 world, Quaternion rotation, float scale)
        {
            _show = show;
            if (!show || _root == null) return;
            _root.transform.position = new Vector3((float)world.X, (float)world.Y, (float)world.Z);
            _root.transform.rotation = rotation;
            _root.transform.localScale = new Vector3(scale, scale, scale);
        }

        /* Hooks a camera that draws the model only in sub-pixel mode. */
        internal void AttachSubpixel(Camera cam)
        {
            if (cam == null) return;
            var hook = cam.gameObject.AddComponent<ModelRenderHook>();
            hook.Model = this;
            hook.Subpixel = true;
            _hooks.Add(hook);
        }

        internal void SetVisible(bool on, bool subpixelPass)
        {
            bool v = on && _show && subpixelPass == SubpixelMode;
            for (int i = 0; i < _renderers.Count; i++)
                if (_renderers[i] != null) _renderers[i].enabled = v;
            Light(v);
        }

        /*
         * Around one camera's render of a command camera's own model. In
         * shade the model is moved to ShadeLayer, which the camera is made to
         * draw and the Sun's light is made to leave out, so the scene's ambient
         * light and the craft's own lamps light it as they would the craft.
         * Its engines' plumes are shown with it.
         */
        internal void BeginRender(Camera cam, bool subpixelPass)
        {
            bool shown = _show && subpixelPass == SubpixelMode;
            var sun = Sun.Instance != null ? Sun.Instance.sunLight : null;
            if (shown && ShadeLayer >= 0 && cam != null && _shadeCamera == null)
            {
                int bit = 1 << ShadeLayer;
                MoveTo(ShadeLayer);
                _shadeCamera = cam;
                _shadeCameraMask = cam.cullingMask;
                cam.cullingMask |= bit;
                if (sun != null)
                {
                    _shadeSun = sun;
                    _shadeSunMask = sun.cullingMask;
                    sun.cullingMask &= ~bit;
                }
            }
            SetVisible(true, subpixelPass);
            if (shown && Plumes && cam != null)
            {
                int layer = _shadeCamera != null ? ShadeLayer : CommandCameraMarker.PickLayer(cam.cullingMask);
                _plumesShown = layer >= 0 && PastPlumes.Reveal(this, layer);
            }
        }

        internal void EndRender(bool subpixelPass)
        {
            SetVisible(false, subpixelPass);
            if (_plumesShown) PastPlumes.Hide();
            _plumesShown = false;
            if (_shadeCamera == null) return;
            _shadeCamera.cullingMask = _shadeCameraMask;
            _shadeCamera = null;
            if (_shadeSun != null) _shadeSun.cullingMask = _shadeSunMask;
            _shadeSun = null;
            MoveBack();
        }

        /* The craft's own lamps, lighting only the layer the model was moved to, and only while it is shown there. */
        private void Light(bool on)
        {
            if (!_shines) return;
            float scale = _root != null ? _root.transform.lossyScale.x : 1f;
            for (int i = 0; i < _poses.Count; i++)
                if (_poses[i].Shines) _poses[i].Light(on && _layer >= 0, _layer, scale);
        }

        /*
         * Moves every renderer to `layer`, out of reach of the scene's
         * reflection probe, which shows what is round the active craft now.
         * MoveBack undoes it, so the next camera finds the model as built.
         */
        internal void MoveTo(int layer)
        {
            MoveBack();
            _layer = layer;
            for (int i = 0; i < _renderers.Count; i++)
            {
                var r = _renderers[i];
                if (r == null) continue;
                _moved.Add(new Moved { Renderer = r, Layer = r.gameObject.layer, Probes = r.reflectionProbeUsage });
                r.gameObject.layer = layer;
                r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            }
        }

        internal void MoveBack()
        {
            if (_layer >= 0) Light(false);
            _layer = -1;
            for (int i = _moved.Count - 1; i >= 0; i--)
            {
                var m = _moved[i];
                if (m.Renderer == null) continue;
                m.Renderer.gameObject.layer = m.Layer;
                m.Renderer.reflectionProbeUsage = m.Probes;
            }
            _moved.Clear();
        }

        /* The scene was torn down under it. */
        public bool Gone => _root == null;

        public void Dispose()
        {
            /* The camera's mask and the Sun's are shared: a model gone mid-render still hands them back. */
            if (_shadeCamera != null || _plumesShown) EndRender(SubpixelMode);
            foreach (var h in _hooks) if (h != null) UnityEngine.Object.Destroy(h);
            _hooks.Clear();
            for (int i = 0; i < _poses.Count; i++) if (_poses[i].Fairs) _poses[i].DropPanels();
            if (_root != null) UnityEngine.Object.Destroy(_root);
        }

        /* Renderers and transforms only. Behaviours go first, then renderers
           that depend on other components, then the rest. */
        private static void Strip(GameObject go)
        {
            foreach (var c in go.GetComponentsInChildren<MonoBehaviour>(true)) Kill(c);
            foreach (var c in go.GetComponentsInChildren<Renderer>(true))
                if (!(c is MeshRenderer) && !(c is SkinnedMeshRenderer)) Kill(c);
            foreach (var c in go.GetComponentsInChildren<Component>(true))
            {
                if (c == null || c is Transform || c is MeshFilter || c is MeshRenderer || c is SkinnedMeshRenderer) continue;
                Kill(c);
            }
        }

        private static void Kill(Component c)
        {
            try { UnityEngine.Object.DestroyImmediate(c); }
            catch (Exception) { /* a component another depends on; harmless once renderers are off */ }
        }

        /*
         * From mesh bounds rather than Renderer.bounds, which a disabled renderer
         * does not keep current. Sorts out the meshes of the parts with poses,
         * so a panel that opens has only those measured again.
         */
        private double MeasureRadius(Vector3 localCentre)
        {
            var root = _root.transform;
            var still = new List<MeshFilter>();
            _posedMeshes.Clear();
            foreach (var mf in _root.GetComponentsInChildren<MeshFilter>(true))
            {
                var node = mf.transform;
                while (node.parent != null && node.parent != root) node = node.parent;
                (_posedNodes.Contains(node) ? _posedMeshes : still).Add(mf);
            }
            _stillRadius = Reach(still, localCentre);
            return Math.Max(_stillRadius, Reach(_posedMeshes, localCentre));
        }

        /* In the root's own units: a model is measured again while placed, perhaps shrunk as a proxy. */
        private double Reach(List<MeshFilter> meshes, Vector3 localCentre)
        {
            var root = _root.transform;
            double r = 0;
            for (int i = 0; i < meshes.Count; i++)
            {
                var mf = meshes[i];
                if (mf == null || !ShownInModel(mf.transform, root)) continue;
                var mesh = mf.sharedMesh;
                if (mesh == null) continue;
                var t = mf.transform;
                var local = root.InverseTransformPoint(t.TransformPoint(mesh.bounds.center));
                double d = (local - localCentre).magnitude + MaxAxisReach(t, root, mesh.bounds.extents);
                if (d > r) r = d;
            }
            return Math.Max(r, 1.0);
        }

        /* Not switched off by its variant or with its part. The root itself may be off while its parts change. */
        private static bool ShownInModel(Transform t, Transform root)
        {
            for (; t != null && t != root; t = t.parent)
                if (!t.gameObject.activeSelf) return false;
            return true;
        }

        /* A mesh's extents in the root's units: its scale relative to the root's. */
        private static double MaxAxisReach(Transform t, Transform root, Vector3 extents)
        {
            var s = t.lossyScale;
            var rs = root.lossyScale;
            float scale = Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z)));
            float rootScale = Mathf.Max(Mathf.Abs(rs.x), Mathf.Max(Mathf.Abs(rs.y), Mathf.Abs(rs.z)));
            return rootScale > 0 ? extents.magnitude * scale / rootScale : extents.magnitude * scale;
        }
    }

    /* On each local layer of the command camera; Unity calls back around each
       explicit Render(). */
    internal sealed class ModelRenderHook : MonoBehaviour
    {
        internal CommandCameraTargetModel Model;
        internal bool Subpixel;

        private Camera _camera;

        private void OnPreCull()
        {
            if (_camera == null) _camera = GetComponent<Camera>();
            Model?.BeginRender(_camera, Subpixel);
        }

        private void OnPostRender() => Model?.EndRender(Subpixel);
    }
}
