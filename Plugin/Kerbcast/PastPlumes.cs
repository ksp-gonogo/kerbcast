using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Kerbcast
{
    /*
     * The exhaust of engines that burned at a recorded instant, drawn with
     * the stand-ins of a camera that shows it: one plume from each nozzle,
     * shaped, coloured and lit as the engine's own particle effects draw it
     * (PlumeSources, PlumeLit), or in a plain look of its family (PlumeShape)
     * for an engine drawn some other way.
     *
     * Every plume of a picture is one mesh of soft quads turned to the lens,
     * which is Unity's origin there. They only add light and never write
     * depth, so their order among themselves does not matter, while craft and
     * ground in front of one hide it as they would anything else.
     *
     * Their smoke is drawn too, as the game's own smoke particles would
     * have left it (SmokeTrail): each particle where the nozzle was when it
     * was thrown out, drifted and grown since, with the game's own smoke
     * material, so it is lit as the game lights it. Smoke hides what is
     * behind it, so its particles are drawn furthest first.
     *
     * Begin, Add for each stand-in placed, End, and Hide once the picture is
     * drawn. The meshes and materials are shared by every camera, made for
     * the first engine that needs them and gone with the scene. A camera
     * whose lens is not Unity's origin gives it to Begin, and the sheets are
     * placed there. One that draws them only around its own renders hides
     * them after End and shows them again with Reveal, which holds only
     * until the next picture begins.
     */
    internal static class PastPlumes
    {
        private const string Tag = "[Kerbcast][PICTURE]";
        /* Past this many in one picture the rest are left out: the stand-ins come largest first. */
        private const int MaxPlumes = 96;
        private const double KPaPerAtm = 101.325;
        /* Smoke particles in one picture at most, and from one emitter, past which each drawn stands for more of the game's. */
        private const int MaxPuffs = 2048;
        private const int MostPerEmitter = 128, LeastPerEmitter = 16;
        /*
         * The recorded motion is read at this spacing over a smoke's life, and
         * at no more than MaxSamples instants: as many reads as a parachute's
         * turn takes (ChuteLook.TryCanopyFacing).
         */
        private const double SampleStepS = 0.1;
        private const int MaxSamples = 64;
        private const float CostLogS = 10f;

        /* An engine module of a part type, read from its prefab once. */
        private sealed class EngineType
        {
            public byte Module;
            public string Transforms;
            public PlumeNozzle[] Nozzles;
            /* The game's own flame, null for the plain look; and how its thrust falls in air, which some of the game's effects follow. */
            public PlumeLook Look;
            public FloatCurve Efficiency;
            public bool BreathesAir;
            /* Its smoke, none for an engine without; and whether it has smoke but no flame. */
            public SmokeSpec[] Smoke;
            public bool NoFlame;
        }

        /* One engine of a stand-in: its nozzles' places on the model, and how it burns at the instant shown. */
        private sealed class Engine
        {
            public uint Part;
            public EngineType Type;
            public readonly List<Transform> Places = new List<Transform>();
            public float Power;
            /* Its smoke emitters, and the material each draws with. */
            public readonly List<SmokeEmitter> Smoke = new List<SmokeEmitter>();
            public readonly List<Material> SmokeLooks = new List<Material>();
            /* What was last read of it while sampling, held over the stretch it stays so. */
            public float Flags, Throttle;
            public double FlagsFrom, FlagsUntil, ThrottleFrom, ThrottleUntil;
        }

        /* A stand-in's engines, and the stretch of the history over which what was read of them holds. */
        private sealed class Engines
        {
            public Composition Of;
            public readonly List<Engine> All = new List<Engine>();
            public PartStateHistory States;
            public int Version;
            public double From, Until;
            public bool Burning;
            public bool Failed;
            /* Smoke emitters over all its engines, the longest any smoke lives, and the most particles drawn from one. */
            public int Smokes;
            public double SmokeAgeS;
            public int PerEmitter;
        }

        private static readonly EngineType[] None = new EngineType[0];
        private static readonly Dictionary<string, EngineType[]> s_types = new Dictionary<string, EngineType[]>();
        private static readonly ConditionalWeakTable<CommandCameraTargetModel, Engines> s_engines = new ConditionalWeakTable<CommandCameraTargetModel, Engines>();
        private static readonly ConditionalWeakTable<CommandCameraTargetModel, Engines>.CreateValueCallback s_new = _ => new Engines();
        private static PlumeSheet s_sheet;
        private static bool s_noShader, s_warned;
        private static int s_plumes;

        /* One smoke particle of the picture, placed round the lens. */
        private struct Puff
        {
            public Vector3 At, Up;
            public float Far, Size, Angle;
            public Color Colour;
            public int Sheet;
        }

        private static readonly List<Puff> s_puffs = new List<Puff>();
        private static readonly List<SmokePuff> s_scratch = new List<SmokePuff>();
        private static readonly List<SmokeSheet> s_smokeSheets = new List<SmokeSheet>();
        private static readonly Dictionary<Material, int> s_sheetOf = new Dictionary<Material, int>();
        private static readonly Comparison<Puff> s_furthestFirst = (a, b) => b.Far.CompareTo(a.Far);
        /* The material colour of the emitter being placed, which its particles carry since emitters share a sheet. */
        private static readonly float[] s_tint = { 1, 1, 1, 1 };
        private static SmokeSample[] s_samples = new SmokeSample[MaxSamples + 2];
        private static SmokeRun[] s_runs = new SmokeRun[64];
        private static float s_tanHalfFov = 1f;
        /* The lens the picture is drawn from, in Unity's world, and what Reveal shows it for. */
        private static Vector3 s_eye;
        private static object s_owner;
        /* What this picture drew spans, round the lens: nothing until s_reachFrom. */
        private static Vector3 s_reachMin, s_reachMax;
        private static bool s_reachFrom;
        private static long s_smokeTicks;
        private static int s_smokeFrames, s_smokeMost;
        private static double s_smokeSumMs, s_smokeMaxMs;
        private static long s_smokeSumPuffs;
        private static float s_smokeLoggedAt;
        /* Where the smoke drawn since the last cost line was: nearest and furthest from the lens, and summed over puffs its share of the picture's height, its alpha, and how far below its emitter it lies along the craft. */
        private static double s_smokeNearM = double.PositiveInfinity, s_smokeFarM, s_smokeScreen, s_smokeAlpha, s_smokeDropM;

        /* `view`, when known, caps a smoke particle's share of the picture as the game does. */
        public static void Begin(Camera view = null, Vector3 eye = default, object owner = null)
        {
            s_plumes = 0;
            s_eye = eye;
            s_owner = owner;
            s_reachFrom = false;
            if (s_sheet != null) s_sheet.Clear();
            for (int i = 0; i < s_smokeSheets.Count; i++)
                if (s_smokeSheets[i] != null) s_smokeSheets[i].Clear();
            s_puffs.Clear();
            s_smokeTicks = 0;
            if (view != null) s_tanHalfFov = Mathf.Tan(0.5f * view.fieldOfView * Mathf.Deg2Rad);
        }

        /* The plumes of `model`, already placed and `scale` its true size, as craft `pid`'s engines burned at `ut`. */
        public static void Add(CommandCameraTargetModel model, uint pid, double ut, float scale)
        {
            if (model.Parts == null) return;
            var engines = s_engines.GetValue(model, s_new);
            if (engines.Failed) return;
            try
            {
                if (!ReferenceEquals(engines.Of, model.Parts)) Find(engines, model);
                if (engines.All.Count == 0) return;
                var track = LightHistoryHost.History.TrackFor(pid, ut);
                if (track?.States == null) return;
                if (!s_noShader)
                {
                    Read(engines, track.States, ut);
                    if (engines.Burning)
                    {
                        double atm = AirAt(track, ut);
                        for (int i = 0; i < engines.All.Count; i++) Draw(engines.All[i], atm, scale);
                    }
                }
                if (engines.Smokes > 0) AddSmoke(engines, model, pid, track.States, ut, scale);
            }
            catch (Exception ex)
            {
                engines.Failed = true;
                if (!s_warned) Debug.LogWarning($"{Tag} event=past-plumes a stand-in's engines are drawn without exhaust: {ex}");
                s_warned = true;
            }
        }

        /* Shows what was added on `layer`. */
        public static void End(int layer)
        {
            if (s_plumes > 0 && s_sheet != null) s_sheet.Show(layer, s_eye);
            if (s_puffs.Count > 0) ShowSmoke(layer);
            NoteSmokeCost();
        }

        /* Shows on `layer` again what End showed, while the picture that `owner` began is still the last one; false when it is not. */
        public static bool Reveal(object owner, int layer)
        {
            if (owner == null || !ReferenceEquals(owner, s_owner)) return false;
            if (s_plumes > 0 && s_sheet != null) s_sheet.Reveal(layer);
            for (int i = 0; i < s_smokeSheets.Count; i++)
                if (s_smokeSheets[i] != null) s_smokeSheets[i].Reveal(layer);
            return true;
        }

        /* How far from `centre`, round the lens, anything the picture drew can reach; 0 for nothing drawn. */
        public static float ReachFrom(Vector3 centre)
        {
            if (!s_reachFrom) return 0f;
            var far = Vector3.Max(s_reachMax - centre, centre - s_reachMin);
            return far.magnitude;
        }

        private static void Grow(Vector3 at, float radius)
        {
            var r = new Vector3(radius, radius, radius);
            if (!s_reachFrom)
            {
                s_reachMin = at - r;
                s_reachMax = at + r;
                s_reachFrom = true;
                return;
            }
            s_reachMin = Vector3.Min(s_reachMin, at - r);
            s_reachMax = Vector3.Max(s_reachMax, at + r);
        }

        public static void Hide()
        {
            if (s_sheet != null) s_sheet.Hide();
            for (int i = 0; i < s_smokeSheets.Count; i++)
                if (s_smokeSheets[i] != null) s_smokeSheets[i].Hide();
        }

        private static void Find(Engines engines, CommandCameraTargetModel model)
        {
            engines.Of = model.Parts;
            engines.States = null;
            engines.All.Clear();
            engines.Smokes = 0;
            engines.SmokeAgeS = 0;
            foreach (var p in model.Parts.Parts)
            {
                var types = TypesOf(p.Name);
                if (types.Length == 0) continue;
                var node = model.NodeOf(p.Pid);
                if (node == null || node.childCount == 0) continue;
                foreach (var type in types)
                {
                    var engine = new Engine { Part = p.Pid, Type = type };
                    /* The game's own search, in its own order, so a nozzle's share of the thrust goes to the right one. */
                    Part.FindHeirarchyTransforms(node.GetChild(0), type.Transforms, engine.Places);
                    if (engine.Places.Count != type.Nozzles.Length) continue;
                    engines.All.Add(engine);
                    if (type.Smoke != null) FindSmoke(engines, engine, type, node, model.Root);
                }
            }
            if (engines.Smokes == 0) return;
            engines.PerEmitter = Math.Max(LeastPerEmitter, Math.Min(MostPerEmitter, MaxPuffs / engines.Smokes));
            foreach (var engine in engines.All)
                for (int k = 0; k < engine.Smoke.Count; k++)
                {
                    var e = engine.Smoke[k];
                    e.Stride = SmokeTrail.StrideFor(e.Source, engines.PerEmitter);
                    engine.Smoke[k] = e;
                }
        }

        /* Where each of an engine's smoke emitters sits on the stand-in, in its root part's axes, as the game hangs them on the part. */
        private static void FindSmoke(Engines engines, Engine engine, EngineType type, Transform node, Transform root)
        {
            if (root == null) return;
            var places = new List<Transform>();
            for (int s = 0; s < type.Smoke.Length; s++)
            {
                var spec = type.Smoke[s];
                places.Clear();
                if (spec.Transform == null)
                {
                    Put(engines, engine, spec, s, node.localPosition + node.localRotation * spec.PartAt, node.localRotation * spec.PartTurn);
                    continue;
                }
                if (spec.Every) Part.FindHeirarchyTransforms(node.GetChild(0), spec.Transform, places);
                else
                {
                    var first = Part.FindHeirarchyTransform(node.GetChild(0), spec.Transform);
                    if (first != null) places.Add(first);
                }
                var back = Quaternion.Inverse(root.rotation);
                foreach (var place in places)
                    Put(engines, engine, spec, s, root.InverseTransformPoint(place.TransformPoint(spec.PartAt)), back * place.rotation * spec.PartTurn);
            }
        }

        private static void Put(Engines engines, Engine engine, SmokeSpec spec, int source, Vector3 at, Quaternion turn)
        {
            engine.Smoke.Add(new SmokeEmitter
            {
                Source = spec.Source,
                At = new DVec3(at.x, at.y, at.z),
                Turn = new DQuat(turn.x, turn.y, turn.z, turn.w).Normalized,
                Row = engines.Smokes,
                Seed = SmokeTrail.SeedOf(engine.Part, engine.Type.Module * 256 + engine.Smoke.Count, source),
            });
            engine.SmokeLooks.Add(spec.Material);
            engines.Smokes++;
            engines.SmokeAgeS = Math.Max(engines.SmokeAgeS, spec.Source.MostAgeS);
        }

        private static EngineType[] TypesOf(string part)
        {
            if (part == null) return None;
            if (s_types.TryGetValue(part, out var known)) return known;
            List<EngineType> found = null;
            var info = PartLoader.getPartInfoByName(part);
            foreach (var m in PartStates.Of(info))
            {
                if (m.Kind != PartStateKind.Engine) continue;
                EngineType type = null;
                try { type = Describe(info.partPrefab, (ModuleEngines)m.Prefab, part, m.Index); }
                catch (Exception ex)
                {
                    Debug.LogWarning($"{Tag} event=past-plumes part={part} module={m.Index} has no plume: {ex.Message}");
                }
                if (type == null) continue;
                type.Module = m.Index;
                (found ?? (found = new List<EngineType>())).Add(type);
            }
            return s_types[part] = found != null ? found.ToArray() : None;
        }

        /* Null for an engine with no exhaust to see, or nowhere to show it. */
        private static EngineType Describe(Part prefab, ModuleEngines engine, string part, byte module)
        {
            if (engine.propellants == null || string.IsNullOrEmpty(engine.thrustVectorTransformName)) return null;
            var names = new List<string>();
            foreach (var p in engine.propellants) if (p != null) names.Add(p.name);
            var family = PlumeShape.FamilyOf(engine.engineType.ToString(), names);
            if (family == PlumeFamily.None) return null;
            PlumeLook look = null;
            string said;
            try { look = PlumeSources.Of(prefab, engine, out said); }
            catch (Exception ex) { said = "effects could not be read: " + ex.Message; }
            Debug.Log($"{Tag} event=past-plumes part={part} module={module} look={(look == null ? "plain " + family : look.Draws ? "own" : "none")} {said}");
            SmokeSpec[] smoke = null;
            try
            {
                var found = PlumeSources.SmokeOf(prefab, engine, out string smokeSaid);
                if (found.Count > 0) smoke = found.ToArray();
                if (!string.IsNullOrEmpty(smokeSaid)) Debug.Log($"{Tag} event=past-smoke part={part} module={module} {smokeSaid}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} event=past-smoke part={part} module={module} has no smoke: {ex.Message}");
            }
            bool noFlame = look != null && !look.Draws;
            if (noFlame && smoke == null) return null;
            var places = new List<Transform>();
            Part.FindHeirarchyTransforms(prefab.transform.Find("model"), engine.thrustVectorTransformName, places);
            if (places.Count == 0) return null;
            var curve = engine.atmosphereCurve;
            double vacuum = curve != null ? curve.Evaluate(0f) : 0, sea = curve != null ? curve.Evaluate(1f) : 0;
            var shares = engine.thrustTransformMultipliers;
            bool shared = shares != null && shares.Count == places.Count;
            var nozzles = new PlumeNozzle[places.Count];
            bool any = false;
            for (int i = 0; i < nozzles.Length; i++)
            {
                nozzles[i] = PlumeNozzle.Of(family, engine.maxThrust, shared ? shares[i] : 1.0 / nozzles.Length, vacuum, sea);
                any |= nozzles[i].Works;
            }
            if (!any && look == null)
            {
                if (smoke == null) return null;
                noFlame = true;
            }
            return new EngineType
            {
                Transforms = engine.thrustVectorTransformName,
                Nozzles = nozzles,
                Look = look,
                Efficiency = curve,
                BreathesAir = family == PlumeFamily.Jet,
                Smoke = smoke,
                NoFlame = noFlame,
            };
        }

        /* How each engine burned at `ut`. Costs one comparison while none of it changes, as when they are all off. */
        private static void Read(Engines engines, PartStateHistory states, double ut)
        {
            if (ReferenceEquals(states, engines.States) && states.Version == engines.Version && ut >= engines.From && ut < engines.Until) return;
            engines.States = states;
            engines.Version = states.Version;
            engines.From = double.NegativeInfinity;
            engines.Until = double.PositiveInfinity;
            engines.Burning = false;
            for (int i = 0; i < engines.All.Count; i++)
            {
                var e = engines.All[i];
                e.Power = 0;
                if (!states.TryRead(e.Part, e.Type.Module, StateChannel.EngineState, ut, out float flags, ref engines.From, ref engines.Until)) continue;
                if ((EngineFlags)flags != EngineFlags.Ignited) continue;
                if (!states.TryRead(e.Part, e.Type.Module, StateChannel.EnginePower, ut, out float power, ref engines.From, ref engines.Until)) continue;
                e.Power = power;
                engines.Burning |= power >= PlumeShape.OffBelow;
            }
        }

        /*
         * The engine's thrust over the most it gives, at `throttle` in air of
         * `atm` atmospheres: a rocket's falls with its efficiency in air. A
         * jet's depends on its speed too, which is not known here, so it is
         * taken to follow the throttle.
         */
        private static double Thrust(EngineType type, double throttle, double atm)
        {
            if (type.BreathesAir || type.Efficiency == null) return throttle;
            double vacuum = type.Efficiency.Evaluate(0f);
            if (!(vacuum > 0)) return throttle;
            return throttle * Math.Max(0, Math.Min(1, type.Efficiency.Evaluate((float)atm) / vacuum));
        }

        /* The air round the craft at `ut`, in atmospheres. */
        private static double AirAt(HistoryTrack track, double ut) =>
            LightHistoryHost.History.TryStateAt(track, ut, out var state) ? AirAt(state) : 0;

        private static double AirAt(in HistoryState state)
        {
            var bodies = FlightGlobals.Bodies;
            if (state.Body < 0 || state.Body >= bodies.Count) return 0;
            var body = bodies[state.Body];
            double altitude = state.Position.Magnitude - body.Radius;
            return body.atmosphere && altitude < body.atmosphereDepth ? FlightGlobals.getStaticPressure(altitude, body) / KPaPerAtm : 0;
        }

        /* The air's density round the craft, kg/m³, as the game works it out but for the day's and the latitude's change of temperature. */
        private static double DensityAt(in HistoryState state)
        {
            var bodies = FlightGlobals.Bodies;
            if (state.Body < 0 || state.Body >= bodies.Count) return 0;
            var body = bodies[state.Body];
            double altitude = state.Position.Magnitude - body.Radius;
            if (!body.atmosphere || altitude >= body.atmosphereDepth) return 0;
            return body.GetDensity(FlightGlobals.getStaticPressure(altitude, body), body.GetTemperature(altitude));
        }

        /*
         * The smoke of a stand-in's engines at `ut`, from how they ran and
         * where the craft was over the longest life of any of it. Costs a
         * few reads while none of them has run over that time.
         */
        private static void AddSmoke(Engines engines, CommandCameraTargetModel model, uint pid, PartStateHistory states, double ut, float scale)
        {
            var root = model.Root;
            if (root == null || s_puffs.Count >= MaxPuffs || !Smoked(engines, states, ut)) return;
            long t0 = Stopwatch.GetTimestamp();
            int count = Sample(engines, pid, states, ut, out double density);
            for (int i = 0; i < engines.All.Count && count >= 2; i++)
            {
                var engine = engines.All[i];
                for (int k = 0; k < engine.Smoke.Count && s_puffs.Count < MaxPuffs; k++)
                {
                    if (!engine.Smoke[k].Source.TintIn(density, s_tint)) continue;
                    s_scratch.Clear();
                    SmokeTrail.Build(engine.Smoke[k], s_samples, s_runs, count, Math.Min(engines.PerEmitter, MaxPuffs - s_puffs.Count), s_scratch);
                    if (s_scratch.Count > 0) Place(root, scale, engine.Smoke[k], engine.SmokeLooks[k]);
                }
            }
            s_smokeTicks += Stopwatch.GetTimestamp() - t0;
        }

        /* Whether any engine with smoke ran, or changed how it ran, over the longest life of its smoke before `ut`. */
        private static bool Smoked(Engines engines, PartStateHistory states, double ut)
        {
            double since = ut - engines.SmokeAgeS;
            for (int i = 0; i < engines.All.Count; i++)
            {
                var e = engines.All[i];
                if (e.Smoke.Count == 0) continue;
                double from = double.NegativeInfinity, until = double.PositiveInfinity;
                if (!states.TryRead(e.Part, e.Type.Module, StateChannel.EngineState, ut, out float flags, ref from, ref until)) continue;
                if (from > since) return true;
                if ((EngineFlags)flags != EngineFlags.Ignited) continue;
                from = double.NegativeInfinity;
                until = double.PositiveInfinity;
                if (!states.TryRead(e.Part, e.Type.Module, StateChannel.EnginePower, ut, out float power, ref from, ref until)) continue;
                if (power > 1e-5f || from > since) return true;
            }
            return false;
        }

        /*
         * The craft's motion over the smoke's life, on a grid of fixed
         * instants and at `ut` itself, and how each smoke emitter ran at
         * each. Returns the number of samples.
         */
        private static int Sample(Engines engines, uint pid, PartStateHistory states, double ut, out double density)
        {
            var ring = LightHistoryHost.History;
            density = 0;
            if (!ring.TryMotionAt(pid, ut, out var now)) return 0;
            density = DensityAt(now);
            double window = engines.SmokeAgeS;
            double step = Math.Max(SampleStepS, window / (MaxSamples - 1));
            double start = Math.Floor((ut - window) / step) * step;
            int grid = Math.Max(0, (int)Math.Ceiling((ut - start) / step));
            while (grid > 0 && start + (grid - 1) * step >= ut) grid--;
            int count = grid + 1;
            if (s_samples.Length < count) s_samples = new SmokeSample[count];
            if (s_runs.Length < count * engines.Smokes) s_runs = new SmokeRun[count * engines.Smokes];
            var spin = ring.SpinOf(now.Body);
            var parts = engines.Of;
            foreach (var e in engines.All) e.FlagsUntil = e.ThrottleUntil = double.NegativeInfinity;
            for (int j = 0; j < count; j++)
            {
                double t = j < grid ? start + j * step : ut;
                ref var sample = ref s_samples[j];
                sample.Ut = t;
                HistoryState state = now;
                sample.Valid = (j == grid || ring.TryMotionAt(pid, t, out state)) && state.Body == now.Body;
                double atm = double.NaN;
                if (sample.Valid)
                {
                    sample.At = state.Position;
                    sample.Attitude = state.Attitude.Normalized;
                    var c = ring.CompositionAt(pid, t) ?? parts;
                    sample.Com = new DVec3(c.ComX, c.ComY, c.ComZ);
                    sample.Carry = Carry(spin, state.Position, ut - t);
                }
                foreach (var e in engines.All)
                {
                    if (e.Smoke.Count == 0) continue;
                    bool ran = sample.Valid && TryRan(e, states, t, out double throttle) && throttle > 0;
                    if (ran && double.IsNaN(atm)) atm = AirAt(state);
                    double thrust = ran ? Thrust(e.Type, e.Throttle, atm) : 0;
                    for (int k = 0; k < e.Smoke.Count; k++)
                    {
                        var emitter = e.Smoke[k];
                        if (!ran || !emitter.Source.TryRun(e.Throttle, thrust, out var run)) run = default;
                        s_runs[emitter.Row * count + j] = run;
                    }
                }
            }
            return count;
        }

        /* How engine `e` ran at `t`: false while it was not lit. Reads again only once `t` leaves the stretch the last read holds for. */
        private static bool TryRan(Engine e, PartStateHistory states, double t, out double throttle)
        {
            throttle = 0;
            if (!(t >= e.FlagsFrom && t < e.FlagsUntil))
            {
                e.FlagsFrom = double.NegativeInfinity;
                e.FlagsUntil = double.PositiveInfinity;
                if (!states.TryRead(e.Part, e.Type.Module, StateChannel.EngineState, t, out e.Flags, ref e.FlagsFrom, ref e.FlagsUntil))
                {
                    e.FlagsUntil = double.NegativeInfinity;
                    return false;
                }
            }
            if ((EngineFlags)e.Flags != EngineFlags.Ignited) return false;
            if (!(t >= e.ThrottleFrom && t < e.ThrottleUntil))
            {
                e.ThrottleFrom = double.NegativeInfinity;
                e.ThrottleUntil = double.PositiveInfinity;
                if (!states.TryRead(e.Part, e.Type.Module, StateChannel.EnginePower, t, out e.Throttle, ref e.ThrottleFrom, ref e.ThrottleUntil))
                {
                    e.ThrottleUntil = double.NegativeInfinity;
                    return false;
                }
            }
            throttle = e.Throttle;
            return true;
        }

        /*
         * What carries a point left in the air `back` seconds ago to where it
         * is now: the body's turn over that time where its air turns with it,
         * as the game's world does below the height it stops turning, easing
         * out over the band above it as the light time does (BodySpin).
         */
        private static DQuat Carry(in BodySpin spin, DVec3 at, double back)
        {
            if (!spin.Turns) return DQuat.Identity;
            double altitude = at.Magnitude - spin.Radius;
            double weight = altitude <= spin.FromAltitudeM ? 1 : altitude >= spin.FromAltitudeM + spin.BandM ? 0 : 1 - (altitude - spin.FromAltitudeM) / spin.BandM;
            return weight > 0 ? DQuat.FromRotationVector(spin.Rate * (back * weight)) : DQuat.Identity;
        }

        /* The particles just built, round the lens, capped in size as the game caps them on screen. */
        private static void Place(Transform root, float scale, in SmokeEmitter emitter, Material look)
        {
            if (look == null) return;
            var source = emitter.Source;
            if (!s_sheetOf.TryGetValue(look, out int sheet) || s_smokeSheets[sheet] == null)
            {
                var made = SmokeSheet.Make(look);
                if (made == null) return;
                if (s_sheetOf.TryGetValue(look, out sheet)) s_smokeSheets[sheet] = made;
                else
                {
                    sheet = s_smokeSheets.Count;
                    s_smokeSheets.Add(made);
                    s_sheetOf[look] = sheet;
                }
            }
            float most = double.IsInfinity(source.MostOfView) ? float.PositiveInfinity : (float)source.MostOfView * 2f * s_tanHalfFov;
            /* Each particle's turn is taken from the craft's own up, so it stays put as the lens moves. */
            var up = root.up;
            for (int i = 0; i < s_scratch.Count; i++)
            {
                var p = s_scratch[i];
                var at = root.TransformPoint((float)p.At.X, (float)p.At.Y, (float)p.At.Z) - s_eye;
                float far = at.magnitude;
                if (!(far > 1e-3f)) continue;
                float size = Mathf.Min((float)p.Size * scale, most * far);
                Grow(at, 0.5f * size);
                s_smokeNearM = Math.Min(s_smokeNearM, far);
                s_smokeFarM = Math.Max(s_smokeFarM, far);
                s_smokeScreen += size / (2f * far * s_tanHalfFov);
                float alpha = p.A * s_tint[3];
                s_smokeAlpha += alpha;
                s_smokeDropM += emitter.At.Y - p.At.Y;
                s_puffs.Add(new Puff
                {
                    At = at,
                    Up = up,
                    Far = far,
                    Size = size,
                    Angle = (float)p.Angle,
                    Colour = new Color(p.R * s_tint[0], p.G * s_tint[1], p.B * s_tint[2], alpha),
                    Sheet = sheet,
                });
            }
        }

        private static void ShowSmoke(int layer)
        {
            s_puffs.Sort(s_furthestFirst);
            for (int i = 0; i < s_smokeSheets.Count; i++)
                if (s_smokeSheets[i] != null) s_smokeSheets[i].Clear();
            for (int i = 0; i < s_puffs.Count; i++)
            {
                var p = s_puffs[i];
                var sheet = s_smokeSheets[p.Sheet];
                if (sheet != null) sheet.Add(p.At, p.Far, p.Size, p.Angle, p.Colour, p.Up);
            }
            for (int i = 0; i < s_smokeSheets.Count; i++)
                if (s_smokeSheets[i] != null) s_smokeSheets[i].Show(layer, s_eye);
        }

        /* What the smoke cost each picture that drew any, logged every CostLogS while it does. */
        private static void NoteSmokeCost()
        {
            if (s_smokeTicks == 0 && s_puffs.Count == 0) return;
            double ms = s_smokeTicks * 1000.0 / Stopwatch.Frequency;
            s_smokeFrames++;
            s_smokeSumMs += ms;
            s_smokeMaxMs = Math.Max(s_smokeMaxMs, ms);
            s_smokeSumPuffs += s_puffs.Count;
            s_smokeMost = Math.Max(s_smokeMost, s_puffs.Count);
            float now = Time.realtimeSinceStartup;
            if (now - s_smokeLoggedAt < CostLogS) return;
            double puffs = Math.Max(1, s_smokeSumPuffs);
            Debug.Log($"{Tag} event=past-smoke cost pictures={s_smokeFrames} meanMs={s_smokeSumMs / s_smokeFrames:F3} maxMs={s_smokeMaxMs:F3} "
                + $"meanPuffs={(double)s_smokeSumPuffs / s_smokeFrames:F0} maxPuffs={s_smokeMost} nearM={(s_smokeSumPuffs > 0 ? s_smokeNearM : 0):F1} farM={s_smokeFarM:F0} "
                + $"meanHeight={s_smokeScreen / puffs:F3} meanAlpha={s_smokeAlpha / puffs:F2} meanDropM={s_smokeDropM / puffs:F1} softParticles={QualitySettings.softParticles}");
            s_smokeLoggedAt = now;
            s_smokeFrames = s_smokeMost = 0;
            s_smokeSumMs = s_smokeMaxMs = 0;
            s_smokeSumPuffs = 0;
            s_smokeNearM = double.PositiveInfinity;
            s_smokeFarM = s_smokeScreen = s_smokeAlpha = s_smokeDropM = 0;
        }

        private static void Draw(Engine engine, double atm, float scale)
        {
            var type = engine.Type;
            if (type.NoFlame) return;
            PlumeLit lit = null;
            if (type.Look != null && (lit = type.Look.At(engine.Power, Thrust(type, engine.Power, atm))) == null) return;
            for (int i = 0; i < engine.Places.Count && s_plumes < MaxPlumes; i++)
            {
                PlumeShape shape;
                if (lit != null) shape = new PlumeShape(lit);
                else if (!type.Nozzles[i].TryAt(engine.Power, atm, out shape)) continue;
                var place = engine.Places[i];
                if (place == null) continue;
                if (s_sheet == null && (s_sheet = PlumeSheet.Make()) == null)
                {
                    s_noShader = true;
                    return;
                }
                var nozzle = place.position - s_eye;
                s_sheet.Add(shape, nozzle, place.forward, scale);
                Grow(nozzle, (float)shape.ReachM() * scale);
                s_plumes++;
            }
        }
    }

    /* The mesh every plume of a picture is drawn as. It lives on an object of the scene, and frees what it made when that goes. */
    internal sealed class PlumeSheet : MonoBehaviour
    {
        private const int TextureSize = 64;
        /* Only shaders that add light and leave depth alone: any other would paint boxes. */
        private static readonly string[] ShaderNames = { "KSP/Particles/Additive", "Legacy Shaders/Particles/Additive", "Particles/Additive" };
        private static readonly int TintColorId = Shader.PropertyToID("_TintColor");

        private Mesh _mesh;
        private Material _material;
        private Texture2D _texture;
        private MeshRenderer _renderer;
        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<Vector2> _uv = new List<Vector2>();
        private readonly List<Color> _colors = new List<Color>();
        private readonly List<int> _triangles = new List<int>();

        /* Null without a shader to draw with. */
        public static PlumeSheet Make()
        {
            Shader shader = null;
            foreach (var name in ShaderNames)
            {
                shader = Shader.Find(name);
                if (shader != null) break;
            }
            if (shader == null)
            {
                Debug.LogWarning($"[Kerbcast][PICTURE] event=past-plumes off: none of {string.Join(", ", ShaderNames)} found");
                return null;
            }
            var go = new GameObject("Kerbcast_PastPlumes");
            var sheet = go.AddComponent<PlumeSheet>();
            sheet._texture = Blob();
            /* After every other see-through thing on the layer, so that glass near a flame cannot change places with it. */
            sheet._material = new Material(shader) { mainTexture = sheet._texture, renderQueue = 3100 };
            /* The shader doubles its tint. */
            if (sheet._material.HasProperty(TintColorId)) sheet._material.SetColor(TintColorId, new Color(0.5f, 0.5f, 0.5f, 0.5f));
            sheet._mesh = new Mesh { name = "Kerbcast_PastPlumes" };
            sheet._mesh.MarkDynamic();
            go.AddComponent<MeshFilter>().sharedMesh = sheet._mesh;
            sheet._renderer = go.AddComponent<MeshRenderer>();
            sheet._renderer.sharedMaterial = sheet._material;
            sheet._renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            sheet._renderer.receiveShadows = false;
            sheet._renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            sheet._renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            sheet._renderer.enabled = false;
            Debug.Log($"[Kerbcast][PICTURE] event=past-plumes ready shader='{shader.name}'");
            return sheet;
        }

        /* White, with the falloff PlumeShape.Seen counts on in its alpha. */
        private static Texture2D Blob()
        {
            var texture = new Texture2D(TextureSize, TextureSize, TextureFormat.RGBA32, false)
            {
                name = "Kerbcast_PlumeBlob",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            for (int y = 0; y < TextureSize; y++)
                for (int x = 0; x < TextureSize; x++)
                {
                    float dx = 2f * x / (TextureSize - 1) - 1f, dy = 2f * y / (TextureSize - 1) - 1f;
                    float a = Mathf.Max(0f, 1f - dx * dx - dy * dy);
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, a * a));
                }
            texture.Apply(false, true);
            return texture;
        }

        public void Clear()
        {
            _vertices.Clear();
            _uv.Clear();
            _colors.Clear();
            _triangles.Clear();
        }

        /* One plume from `nozzle` along `axis`, seen from the origin. `scale` shrinks it with a stand-in drawn closer than it is. */
        public void Add(in PlumeShape shape, Vector3 nozzle, Vector3 axis, float scale)
        {
            for (int i = 0; i < PlumeShape.Puffs; i++)
            {
                var puff = shape.PuffAt(i);
                var at = nozzle + axis * ((float)puff.Along * scale);
                float distance = at.magnitude;
                float near = (float)PlumeShape.NearFade(distance, puff.Radius * scale);
                if (near <= 0f) continue;
                var toward = at / distance;
                var along = axis - toward * Vector3.Dot(axis, toward);
                float sin = Mathf.Min(1f, along.magnitude);
                /* Looked at end on a puff is round, and any way up will do. */
                if (sin > 1e-3f) along /= sin;
                else along = Vector3.Cross(toward, Mathf.Abs(toward.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                PlumeShape.Seen(puff, sin, shape.EndOn, out double half, out double gain);
                float light = (float)gain * near;
                Quad(at, along * ((float)half * scale), Vector3.Cross(toward, along) * ((float)puff.Radius * scale),
                    new Color(puff.R * light, puff.G * light, puff.B * light, 1f));
            }
        }

        private void Quad(Vector3 at, Vector3 right, Vector3 up, Color colour)
        {
            int b = _vertices.Count;
            _vertices.Add(at - right - up);
            _vertices.Add(at + right - up);
            _vertices.Add(at - right + up);
            _vertices.Add(at + right + up);
            _uv.Add(new Vector2(0, 0));
            _uv.Add(new Vector2(1, 0));
            _uv.Add(new Vector2(0, 1));
            _uv.Add(new Vector2(1, 1));
            for (int i = 0; i < 4; i++) _colors.Add(colour);
            /* Wound to face the lens, once: both ways round would draw it twice as bright under a shader that shows both sides. */
            _triangles.Add(b); _triangles.Add(b + 2); _triangles.Add(b + 1);
            _triangles.Add(b + 2); _triangles.Add(b + 3); _triangles.Add(b + 1);
        }

        public void Show(int layer, Vector3 at)
        {
            _mesh.Clear();
            _mesh.SetVertices(_vertices);
            _mesh.SetUVs(0, _uv);
            _mesh.SetColors(_colors);
            _mesh.SetTriangles(_triangles, 0, false);
            _mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e9f);
            transform.position = at;
            Reveal(layer);
        }

        public void Reveal(int layer)
        {
            gameObject.layer = layer;
            _renderer.enabled = true;
        }

        public void Hide()
        {
            if (_renderer != null) _renderer.enabled = false;
        }

        private void OnDestroy()
        {
            Destroy(_mesh);
            Destroy(_material);
            Destroy(_texture);
        }
    }

    /*
     * The mesh one smoke material's particles are drawn as, with a copy of
     * the game's own material, so its texture, tint and lighting are the
     * game's. Particles come furthest first and keep that order.
     */
    internal sealed class SmokeSheet : MonoBehaviour
    {
        /* Before the flames, which add light on top of whatever smoke lies over them. */
        private const int MostQueue = 3099;
        /* Each emitter's own colour rides on its particles, so the sheet's is white. */
        private static readonly int TintColorId = Shader.PropertyToID("_TintColor");

        private Mesh _mesh;
        private Material _material;
        private MeshRenderer _renderer;
        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<Vector3> _normals = new List<Vector3>();
        private readonly List<Vector2> _uv = new List<Vector2>();
        private readonly List<Color> _colors = new List<Color>();
        private readonly List<int> _triangles = new List<int>();
        private Vector3 _min, _max;

        public static SmokeSheet Make(Material look)
        {
            if (look == null || look.shader == null) return null;
            var go = new GameObject("Kerbcast_PastSmoke_" + look.name);
            var sheet = go.AddComponent<SmokeSheet>();
            sheet._material = new Material(look);
            if (sheet._material.renderQueue > MostQueue) sheet._material.renderQueue = MostQueue;
            if (sheet._material.HasProperty(TintColorId)) sheet._material.SetColor(TintColorId, Color.white);
            sheet._mesh = new Mesh { name = "Kerbcast_PastSmoke" };
            sheet._mesh.MarkDynamic();
            go.AddComponent<MeshFilter>().sharedMesh = sheet._mesh;
            sheet._renderer = go.AddComponent<MeshRenderer>();
            sheet._renderer.sharedMaterial = sheet._material;
            sheet._renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            sheet._renderer.receiveShadows = false;
            sheet._renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            sheet._renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            sheet._renderer.enabled = false;
            Debug.Log($"[Kerbcast][PICTURE] event=past-smoke ready material='{look.name}' shader='{look.shader.name}' queue={sheet._material.renderQueue}");
            return sheet;
        }

        public void Clear()
        {
            _vertices.Clear();
            _normals.Clear();
            _uv.Clear();
            _colors.Clear();
            _triangles.Clear();
        }

        /* One particle at `at`, `far` from the lens at the origin, `size` across, turned `angle` about the way to it, faced to the lens. */
        public void Add(Vector3 at, float far, float size, float angle, Color colour, Vector3 up)
        {
            var toward = at / far;
            var right = Vector3.Cross(up, toward);
            float m = right.magnitude;
            right = m > 1e-4f ? right / m : Vector3.Cross(toward, Mathf.Abs(toward.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            var top = Vector3.Cross(toward, right);
            float c = Mathf.Cos(angle), s = Mathf.Sin(angle), half = 0.5f * size;
            var r = (right * c + top * s) * half;
            var u = (top * c - right * s) * half;
            if (_vertices.Count == 0)
            {
                _min = at - Vector3.one * half;
                _max = at + Vector3.one * half;
            }
            else
            {
                _min = Vector3.Min(_min, at - Vector3.one * half);
                _max = Vector3.Max(_max, at + Vector3.one * half);
            }
            int b = _vertices.Count;
            _vertices.Add(at - r - u);
            _vertices.Add(at + r - u);
            _vertices.Add(at - r + u);
            _vertices.Add(at + r + u);
            _uv.Add(new Vector2(0, 0));
            _uv.Add(new Vector2(1, 0));
            _uv.Add(new Vector2(0, 1));
            _uv.Add(new Vector2(1, 1));
            for (int i = 0; i < 4; i++)
            {
                _colors.Add(colour);
                _normals.Add(-toward);
            }
            /* Wound to face the lens, as PlumeSheet winds its puffs. */
            _triangles.Add(b); _triangles.Add(b + 2); _triangles.Add(b + 1);
            _triangles.Add(b + 2); _triangles.Add(b + 3); _triangles.Add(b + 1);
        }

        public void Show(int layer, Vector3 at)
        {
            if (_vertices.Count == 0)
            {
                _renderer.enabled = false;
                return;
            }
            _mesh.Clear();
            _mesh.SetVertices(_vertices);
            _mesh.SetNormals(_normals);
            _mesh.SetUVs(0, _uv);
            _mesh.SetColors(_colors);
            _mesh.SetTriangles(_triangles, 0, false);
            /* Its true extent, so that Unity sorts it among the other see-through things by where its particles are. */
            _mesh.bounds = new Bounds(0.5f * (_min + _max), _max - _min);
            transform.position = at;
            Reveal(layer);
        }

        /* Shows what the last Show built, if anything. */
        public void Reveal(int layer)
        {
            if (_vertices.Count == 0) return;
            gameObject.layer = layer;
            _renderer.enabled = true;
        }

        public void Hide()
        {
            if (_renderer != null) _renderer.enabled = false;
        }

        private void OnDestroy()
        {
            Destroy(_mesh);
            Destroy(_material);
        }
    }
}
