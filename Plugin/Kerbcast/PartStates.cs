using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace Kerbcast
{
    internal enum PartStateKind : byte
    {
        Variant,
        Deployable,
        Wheel,
        Animate,
        AnimationGroup,
        Ladder,
        Engine,
        Chute,
        Suspension,
        Shroud,
        Clamp,
        Throttle,
        Structure,
        Light,
        Servo,
        Surface,
        Fairing,
    }

    /* One module of a part type whose state is recorded, with what it takes to show that state on a copy of the part's model. */
    internal sealed class PartStateModule
    {
        public byte Index;
        public PartStateKind Kind;
        public string Name;
        /* The prefab's own module, for its settings. */
        public PartModule Prefab;
        /* The place of the module's Animation among the model's, its clip's sampler and its length. */
        public int AnimationAt;
        public Action<GameObject, float> Sample;
        public float Length;
        /* A parachute's second clip, the full canopy opening; Sample and Length are its streamer's. */
        public Action<GameObject, float> SampleOpen;
        public float OpenLength;
    }

    /*
     * Which modules' states are recorded, how each is read from a live part
     * and from a saved one, and how it is put on a stand-in's model.
     *
     * Covered: ModulePartVariants; ModuleDeployablePart and what derives from
     * it (solar panels, antennas, radiators), torn off included;
     * ModuleWheelDeployment (landing gear and legs); ModuleAnimateGeneric
     * (cargo and service bays, shielded ports, most animated parts of other
     * mods); ModuleAnimationGroup (drills) and RetractableLadder, both only as
     * out or in; ModuleEngines, whose exhaust PastPlumes draws;
     * ModuleParachute, stowed, opening, open or cut (ChuteLook);
     * ModuleWheelSuspension, where it holds a leg's foot or a wheel against
     * the ground; ModuleStructuralNode, a fairing base's truss and caps shown
     * or hidden (StructureLook); ModuleLight, its lamp on or off with its
     * colour and the turn of its head (LightLook); BaseServo (robotic hinges,
     * rotors and pistons), where its moving half stands; ModuleControlSurface
     * and ModuleAeroSurface (airbrakes), how the surface is turned while its
     * craft is loaded; ModuleProceduralFairing, its shell's shape and whether
     * it stands (FairingLook); and ModuleJettison, an engine's shroud or a service
     * module's panels on or off (ShroudLook); LaunchClamp, its tower stretched
     * to the ground and its arm held or let go (ClampLook); and
     * FXModuleAnimateThrottle where it runs a clip along its own lagging
     * state, which is how an engine's nozzle glows with heat. A panel's turn towards the Sun
     * and a canopy's into the airflow are worked out rather than recorded
     * (PanelTurn, ChuteLook.TryAirflow).
     * Not covered: wheel steering, a foot's tilt to the ground, a rotor's spin
     * between readings, a control surface or airbrake of a craft out of the scene, a
     * kerbal's own parachute, parachute modules of other mods, a fairing's
     * flags and its panels' fall once jettisoned, and a lamp's blinking and
     * fading.
     *
     * The game's animation classes are reached by name: they live in an
     * assembly this project does not otherwise need to build.
     */
    internal static class PartStates
    {
        private static readonly PartStateModule[] None = new PartStateModule[0];
        private static readonly Dictionary<string, PartStateModule[]> s_types = new Dictionary<string, PartStateModule[]>();

        private static readonly Type s_animation = Type.GetType("UnityEngine.Animation, UnityEngine.AnimationModule");
        private static readonly Type s_clip = Type.GetType("UnityEngine.AnimationClip, UnityEngine.AnimationModule");
        private static readonly MethodInfo s_getClip = s_animation?.GetMethod("GetClip", new[] { typeof(string) });
        private static readonly MethodInfo s_sample = s_clip?.GetMethod("SampleAnimation", new[] { typeof(GameObject), typeof(float) });
        private static readonly PropertyInfo s_length = s_clip?.GetProperty("length");

        /* A part type's recorded modules, worked out once. */
        public static PartStateModule[] Of(AvailablePart info)
        {
            if (info?.partPrefab == null || info.name == null) return None;
            if (s_types.TryGetValue(info.name, out var known)) return known;
            List<PartStateModule> found = null;
            var modules = info.partPrefab.Modules;
            var model = info.partPrefab.transform.Find("model");
            var animations = model != null && s_getClip != null && s_sample != null && s_length != null
                ? model.GetComponentsInChildren(s_animation, true) : new Component[0];
            for (int i = 0; modules != null && i < modules.Count && i <= byte.MaxValue; i++)
            {
                var m = Describe(modules[i], animations);
                if (m == null) continue;
                m.Index = (byte)i;
                m.Name = modules[i].moduleName;
                m.Prefab = modules[i];
                (found ?? (found = new List<PartStateModule>())).Add(m);
            }
            return s_types[info.name] = found != null ? found.ToArray() : None;
        }

        private static PartStateModule Describe(PartModule module, Component[] animations)
        {
            switch (module)
            {
                case ModulePartVariants v:
                    return v.variantList != null && v.variantList.Count > 1 ? new PartStateModule { Kind = PartStateKind.Variant } : null;
                case ModuleEngines _:
                    return new PartStateModule { Kind = PartStateKind.Engine };
                case ModuleDeployablePart d:
                    return d.useAnimation ? Animated(PartStateKind.Deployable, animations, d.animationName, null) : null;
                case ModuleWheels.ModuleWheelDeployment w:
                    return Animated(PartStateKind.Wheel, animations, w.animationStateName, w.animationTrfName);
                case ModuleWheels.ModuleWheelSuspension s:
                    return string.IsNullOrEmpty(s.suspensionTransformName) ? null : new PartStateModule { Kind = PartStateKind.Suspension };
                case ModuleAnimateGeneric a:
                    return Animated(PartStateKind.Animate, animations, a.animationName, null);
                case ModuleAnimationGroup g:
                    return Animated(PartStateKind.AnimationGroup, animations, g.deployAnimationName, null);
                case RetractableLadder l:
                    return Animated(PartStateKind.Ladder, animations, l.ladderRetractAnimationName, l.ladderAnimationRootName);
                case ModuleParachute c when !(c is ModuleEvaChute):
                    return Chute(animations, c);
                case ModuleJettison j:
                    return string.IsNullOrEmpty(j.jettisonName) ? null : new PartStateModule { Kind = PartStateKind.Shroud };
                case ModuleLight l:
                    return string.IsNullOrEmpty(l.lightName) ? null : new PartStateModule { Kind = PartStateKind.Light };
                case ModuleStructuralNode n:
                    return string.IsNullOrEmpty(n.rootObject) ? null : new PartStateModule { Kind = PartStateKind.Structure };
                case Expansions.Serenity.BaseServo sv:
                    return string.IsNullOrEmpty(sv.servoTransformName) ? null : new PartStateModule { Kind = PartStateKind.Servo };
                case ModuleControlSurface cs:
                    return string.IsNullOrEmpty(cs.transformName) ? null : new PartStateModule { Kind = PartStateKind.Surface };
                case ModuleProceduralFairing _:
                    return new PartStateModule { Kind = PartStateKind.Fairing };
                case LaunchClamp c:
                    return Animated(PartStateKind.Clamp, animations, c.anim_decouple_name, c.trf_animationRoot_name)
                        ?? new PartStateModule { Kind = PartStateKind.Clamp };
                /* A clip run by its speed, or blended by its weight, is not a place along it. */
                case FXModuleAnimateThrottle f when f.affectTime && !(f.dependOnEngineState && f.weightOnOperational):
                    return Animated(PartStateKind.Throttle, animations, f.animationName, null);
                default:
                    return null;
            }
        }

        /* The first Animation with the clip, on the named transform when there is one, as the module itself looks for it. */
        private static PartStateModule Animated(PartStateKind kind, Component[] animations, string clipName, string on)
        {
            if (string.IsNullOrEmpty(clipName)) return null;
            for (int i = 0; i < animations.Length; i++)
            {
                if (!string.IsNullOrEmpty(on) && animations[i].name != on) continue;
                var clip = s_getClip.Invoke(animations[i], new object[] { clipName }) as UnityEngine.Object;
                if (clip == null) continue;
                return new PartStateModule
                {
                    Kind = kind,
                    AnimationAt = i,
                    Sample = (Action<GameObject, float>)Delegate.CreateDelegate(typeof(Action<GameObject, float>), clip, s_sample),
                    Length = (float)s_length.GetValue(clip, null),
                };
            }
            return null;
        }

        /*
         * The Animation that holds both of a parachute's clips, as the module
         * picks it. Without one the canopy and cap are still shown or hidden.
         */
        private static PartStateModule Chute(Component[] animations, ModuleParachute c)
        {
            var m = new PartStateModule { Kind = PartStateKind.Chute };
            if (string.IsNullOrEmpty(c.semiDeployedAnimation) || string.IsNullOrEmpty(c.fullyDeployedAnimation)) return m;
            for (int i = 0; i < animations.Length; i++)
            {
                var streamer = s_getClip.Invoke(animations[i], new object[] { c.semiDeployedAnimation }) as UnityEngine.Object;
                var open = s_getClip.Invoke(animations[i], new object[] { c.fullyDeployedAnimation }) as UnityEngine.Object;
                if (streamer == null || open == null) continue;
                m.AnimationAt = i;
                m.Sample = (Action<GameObject, float>)Delegate.CreateDelegate(typeof(Action<GameObject, float>), streamer, s_sample);
                m.Length = (float)s_length.GetValue(streamer, null);
                m.SampleOpen = (Action<GameObject, float>)Delegate.CreateDelegate(typeof(Action<GameObject, float>), open, s_sample);
                m.OpenLength = (float)s_length.GetValue(open, null);
                break;
            }
            return m;
        }

        /* A live module's state into the ring; `jump` when nothing says how it got there from the state before. */
        public static void Observe(LightHistory ring, uint craft, uint part, PartStateModule m, PartModule live, bool packed, bool jump, double ut)
        {
            switch (m.Kind)
            {
                case PartStateKind.Engine:
                    if (!(live is ModuleEngines e)) return;
                    var flags = (e.EngineIgnited ? EngineFlags.Ignited : 0) | (e.flameout ? EngineFlags.Flameout : 0);
                    /* On rails no engine burns, whatever its throttle was left at. */
                    float power = flags == EngineFlags.Ignited && !packed ? Mathf.Clamp01(e.currentThrottle) : 0f;
                    ring.ObservePartState(craft, part, m.Index, StateChannel.EngineState, (float)flags, true, ut);
                    ring.ObservePartState(craft, part, m.Index, StateChannel.EnginePower, power, jump, ut);
                    return;
                case PartStateKind.Variant:
                    if (live is ModulePartVariants v) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, v.GetCurrentVariantIndex(), true, ut);
                    return;
                case PartStateKind.Deployable:
                    if (!(live is ModuleDeployablePart d)) return;
                    ring.ObservePartState(craft, part, m.Index, StateChannel.Look, Position(d), jump, ut);
                    if (d.panelRotationTransform != null && TryRest(m, out var rest))
                        ring.ObservePartState(craft, part, m.Index, StateChannel.PanelTurn, Turned(rest, d.panelRotationTransform.localRotation), jump, ut);
                    return;
                case PartStateKind.Wheel:
                    if (live is ModuleWheels.ModuleWheelDeployment w) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, Mathf.Clamp01(w.position), jump, ut);
                    return;
                case PartStateKind.Animate:
                    if (live is ModuleAnimateGeneric a) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, Mathf.Clamp01(a.animTime), jump, ut);
                    return;
                case PartStateKind.AnimationGroup:
                    if (live is ModuleAnimationGroup g) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, g.isDeployed ? 1f : 0f, true, ut);
                    return;
                case PartStateKind.Ladder:
                    if (live is RetractableLadder l) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, LadderPosition(l.StateName), true, ut);
                    return;
                case PartStateKind.Chute:
                    if (!(live is ModuleParachute c)) return;
                    /* On rails the game zeroes the clip's time but leaves the canopy as it was. */
                    float look = ChuteLook.Of((int)c.deploymentState, packed ? 1f : c.animTime);
                    ring.ObservePartState(craft, part, m.Index, StateChannel.Look, look, jump, ut);
                    if (ChuteLook.CanopyShown(look))
                        ring.ObservePartState(craft, part, m.Index, StateChannel.ChuteSpread, ChuteLook.MostSpread(c.spreadAngle, c.symmetryCount), true, ut);
                    return;
                case PartStateKind.Shroud:
                    if (live is ModuleJettison j) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, Shroud(j), true, ut);
                    return;
                case PartStateKind.Structure:
                    if (live is ModuleStructuralNode n) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, Structure(n), true, ut);
                    return;
                case PartStateKind.Light:
                    if (live is ModuleLight lamp)
                        ObserveLamp(ring, craft, part, m.Index, lamp.isOn, lamp.lightR, lamp.lightG, lamp.lightB, lamp.rotationAngle, lamp.pitchAngle, ut);
                    return;
                case PartStateKind.Suspension:
                    /* The module keeps the place itself while the craft is in physics, and holds it on rails. */
                    if (live is ModuleWheels.ModuleWheelSuspension s && s.suspensionPos != Unset) ObservePlace(ring, craft, part, m.Index, s.suspensionPos, jump, ut);
                    return;
                case PartStateKind.Throttle:
                    if (live is FXModuleAnimateThrottle f) ring.ObservePartState(craft, part, m.Index, StateChannel.Look, Mathf.Clamp01(f.animState), jump, ut);
                    return;
                case PartStateKind.Clamp:
                    if (live is LaunchClamp lc) ObserveClamp(ring, craft, part, m, lc, jump, ut);
                    return;
                case PartStateKind.Servo:
                    if (!(live is Expansions.Serenity.BaseServo sv) || sv.part == null) return;
                    /* The moving half as the module finds it; a rotor turns too far between readings to be drawn along the way. */
                    var moving = sv.part.FindModelTransform(sv.servoTransformName);
                    if (moving != null) ObserveMoving(ring, craft, part, m.Index, moving.localPosition, moving.localRotation, jump || sv is Expansions.Serenity.ModuleRoboticServoRotor, ut);
                    return;
                case PartStateKind.Fairing:
                    if (live is ModuleProceduralFairing pf && pf.xSections != null) ObserveFairing(ring, craft, part, m.Index, true, pf.nArcs, pf.xSections, ut);
                    return;
                case PartStateKind.Surface:
                    if (!(live is ModuleControlSurface cs) || cs.part == null) return;
                    var surface = cs.part.FindModelTransform(cs.transformName);
                    if (surface != null) ObserveMoving(ring, craft, part, m.Index, surface.localPosition, surface.localRotation, jump, ut);
                    return;
            }
        }

        private static void ObserveFairing(LightHistory ring, uint craft, uint part, byte module, bool standing, float sides, List<ProceduralFairings.FairingXSection> sections, double ut)
        {
            int count = FairingLook.Kept(sections.Count);
            ring.ObservePartState(craft, part, module, StateChannel.Look, FairingLook.Of(standing, count), true, ut);
            if (count < 2) return;
            ring.ObservePartState(craft, part, module, StateChannel.FairingSides, sides, true, ut);
            ring.ObservePartState(craft, part, module, StateChannel.FairingSections, count, true, ut);
            for (int i = 0; i < count; i++)
            {
                ring.ObservePartState(craft, part, module, FairingLook.Height(i), sections[i].h, true, ut);
                ring.ObservePartState(craft, part, module, FairingLook.Radius(i), sections[i].r, true, ut);
            }
        }

        private static void ObserveMoving(LightHistory ring, uint craft, uint part, byte module, Vector3 at, Quaternion turn, bool jump, double ut)
        {
            ClampLook.Recorded(turn.x, turn.y, turn.z, turn.w, out float x, out float y, out float z);
            ring.ObservePartState(craft, part, module, StateChannel.MovingX, at.x, jump, ut);
            ring.ObservePartState(craft, part, module, StateChannel.MovingY, at.y, jump, ut);
            ring.ObservePartState(craft, part, module, StateChannel.MovingZ, at.z, jump, ut);
            ring.ObservePartState(craft, part, module, StateChannel.MovingTurnX, x, jump, ut);
            ring.ObservePartState(craft, part, module, StateChannel.MovingTurnY, y, jump, ut);
            ring.ObservePartState(craft, part, module, StateChannel.MovingTurnZ, z, jump, ut);
        }

        /*
         * A clamp as its model stands: the tower's reach from the top of its
         * girder to its foot and its turn, read from the transforms the game
         * placed, so a clamp the game left unstretched is recorded as it is.
         */
        private static void ObserveClamp(LightHistory ring, uint craft, uint part, PartStateModule m, LaunchClamp lc, bool jump, double ut)
        {
            var p = lc.part;
            if (p == null) return;
            bool holding = p.parent != null;
            ring.ObservePartState(craft, part, m.Index, StateChannel.Look, ClampLook.Of(holding, holding ? 0f : ReleaseTime(p, lc)), jump, ut);
            var girder = p.FindModelTransform(lc.trf_towerStretch_name);
            var foot = p.FindModelTransform(lc.trf_anchor_name);
            var top = p.FindModelTransform(lc.trf_towerPivot_name);
            if (girder == null || foot == null || top == null) return;
            ObserveStretch(ring, craft, part, m.Index, Vector3.Distance(foot.position, girder.position), top.localRotation, ut);
        }

        private static void ObserveStretch(LightHistory ring, uint craft, uint part, byte module, float height, Quaternion turn, double ut)
        {
            ClampLook.Recorded(turn.x, turn.y, turn.z, turn.w, out float x, out float y, out float z);
            ring.ObservePartState(craft, part, module, StateChannel.ClampHeight, height, true, ut);
            ring.ObservePartState(craft, part, module, StateChannel.ClampTurnX, x, true, ut);
            ring.ObservePartState(craft, part, module, StateChannel.ClampTurnY, y, true, ut);
            ring.ObservePartState(craft, part, module, StateChannel.ClampTurnZ, z, true, ut);
        }

        private static readonly PropertyInfo s_state = s_animation?.GetProperty("Item", new[] { typeof(string) });
        private static readonly PropertyInfo s_normalizedTime = Type.GetType("UnityEngine.AnimationState, UnityEngine.AnimationModule")?.GetProperty("normalizedTime");

        /* How far a let-go clamp's release clip has run; its end when that cannot be read. */
        private static float ReleaseTime(Part p, LaunchClamp lc)
        {
            var root = s_state != null && s_normalizedTime != null ? p.FindModelTransform(lc.trf_animationRoot_name) : null;
            var anim = root != null ? root.GetComponent(s_animation) : null;
            var state = anim != null ? s_state.GetValue(anim, new object[] { lc.anim_decouple_name }) : null;
            return state != null ? (float)s_normalizedTime.GetValue(state, null) : 1f;
        }

        private static float Shroud(ModuleJettison j)
        {
            var bottom = j.part != null ? j.part.FindAttachNode(j.bottomNodeName) : null;
            return ShroudLook.Of(j.isJettisoned, j.shroudHideOverride, j.ignoreNodes, bottom != null && bottom.attachedPart != null);
        }

        private static void ObserveLamp(LightHistory ring, uint craft, uint part, byte module, bool on, float r, float g, float b, float turn, float pitch, double ut)
        {
            LightLook.Colour(ref r, ref g, ref b);
            ring.ObservePartState(craft, part, module, StateChannel.Look, LightLook.Of(on), true, ut);
            ring.ObservePartState(craft, part, module, StateChannel.LightR, r, true, ut);
            ring.ObservePartState(craft, part, module, StateChannel.LightG, g, true, ut);
            ring.ObservePartState(craft, part, module, StateChannel.LightB, b, true, ut);
            if (Finite(turn)) ring.ObservePartState(craft, part, module, StateChannel.LightTurn, turn, true, ut);
            if (Finite(pitch)) ring.ObservePartState(craft, part, module, StateChannel.LightPitch, pitch, true, ut);
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        /* As the module last set its mesh, which it does only at the start and on a decouple outside the editor. */
        private static float Structure(ModuleStructuralNode n)
        {
            if (n.structTransform != null) return StructureLook.Of(n.structTransform.gameObject.activeSelf);
            var p = n.part;
            bool attached = false;
            if (p != null && n.attachNodeNames != null)
                foreach (var id in n.attachNodeNames.Split(','))
                {
                    var node = p.FindAttachNode(id.Trim());
                    attached |= node != null && node.attachedPart != null;
                }
            return StructureLook.Of(StructureLook.IsShown(n.visibilityState, n.spawnManually, n.spawnState, attached, n.reverseVisibility));
        }

        /* What ModuleWheelSuspension keeps for a place it has not taken yet. */
        private static readonly Vector3 Unset = -Vector3.one;

        private static void ObservePlace(LightHistory ring, uint craft, uint part, byte module, Vector3 at, bool jump, double ut)
        {
            ring.ObservePartState(craft, part, module, StateChannel.SuspensionX, at.x, jump, ut);
            ring.ObservePartState(craft, part, module, StateChannel.SuspensionY, at.y, jump, ut);
            ring.ObservePartState(craft, part, module, StateChannel.SuspensionZ, at.z, jump, ut);
        }

        private static float Position(ModuleDeployablePart d)
        {
            switch (d.deployState)
            {
                case ModuleDeployablePart.DeployState.EXTENDED: return 1f;
                case ModuleDeployablePart.DeployState.RETRACTED: return 0f;
                case ModuleDeployablePart.DeployState.BROKEN: return PartStateHistory.Broken;
                default: return Mathf.Clamp01(d.GetScalar);
            }
        }

        /* The ladder's clip runs from out to in. */
        private static float LadderPosition(string state) => state == "Extended" ? 0f : 1f;

        /*
         * Every recorded state of a craft that is not in the scene, from its
         * save, into the ring. A module whose saved values cannot be read is
         * left out and the rest still go in: returns the first such failure,
         * or null.
         */
        public static string Observe(LightHistory ring, uint craft, ProtoVessel saved, double ut)
        {
            var parts = saved?.protoPartSnapshots;
            if (parts == null) return null;
            string failure = null;
            foreach (var p in parts)
            {
                if (p == null) continue;
                foreach (var m in Of(p.partInfo))
                {
                    try { ObserveSaved(ring, craft, p, m, ut); }
                    catch (Exception ex) { failure = failure ?? $"{m.Name} on {p.partName}: {ex.Message}"; }
                }
            }
            return failure;
        }

        private static void ObserveSaved(LightHistory ring, uint craft, ProtoPartSnapshot p, PartStateModule m, double ut)
        {
            if (m.Kind == PartStateKind.Engine)
            {
                var node = Values(m, p);
                bool lit = node != null && bool.TryParse(node.GetValue("EngineIgnited"), out bool ignited) && ignited;
                ring.ObservePartState(craft, p.persistentId, m.Index, StateChannel.EngineState, (float)(lit ? EngineFlags.Ignited : 0), true, ut);
                ring.ObservePartState(craft, p.persistentId, m.Index, StateChannel.EnginePower, 0f, true, ut);
            }
            else if (m.Kind == PartStateKind.Suspension)
            {
                if (TryPlace(m, p, out var at)) ObservePlace(ring, craft, p.persistentId, m.Index, at, true, ut);
            }
            else if (m.Kind == PartStateKind.Clamp)
            {
                if (TryLook(m, p, out float look)) ring.ObservePartState(craft, p.persistentId, m.Index, StateChannel.Look, look, true, ut);
                if (TryStretch(m, p, out float height, out var turn)) ObserveStretch(ring, craft, p.persistentId, m.Index, height, turn, ut);
            }
            else if (m.Kind == PartStateKind.Light)
            {
                if (TryLamp(m, p, out bool on, out var colour, out float turn, out float pitch))
                    ObserveLamp(ring, craft, p.persistentId, m.Index, on, colour.r, colour.g, colour.b, turn, pitch, ut);
            }
            else if (m.Kind == PartStateKind.Fairing)
            {
                if (TryFairing(m, p, out bool standing, out float sides, out var sections)) ObserveFairing(ring, craft, p.persistentId, m.Index, standing, sides, sections, ut);
            }
            else if (m.Kind == PartStateKind.Servo)
            {
                if (TryServo(m, p, out var at, out var turn)) ObserveMoving(ring, craft, p.persistentId, m.Index, at, turn, true, ut);
            }
            else
            {
                if (TryLook(m, p, out float value)) ring.ObservePartState(craft, p.persistentId, m.Index, StateChannel.Look, value, true, ut);
                if (m.Kind == PartStateKind.Deployable && TrySavedTurn(m, p, out float turned))
                    ring.ObservePartState(craft, p.persistentId, m.Index, StateChannel.PanelTurn, turned, true, ut);
            }
        }

        private static readonly Dictionary<PartModule, Quaternion?> s_rests = new Dictionary<PartModule, Quaternion?>();

        /*
         * How the pivot of a panel or radiator that follows the Sun stands in
         * the part's own model before it turns, as a stand-in's model has it:
         * false for a module that does not follow the Sun.
         */
        private static bool TryRest(PartStateModule m, out Quaternion rest)
        {
            rest = Quaternion.identity;
            if (!(m.Prefab is ModuleDeployablePart d) || !d.isTracking || d.trackingMode != ModuleDeployablePart.TrackingMode.SUN) return false;
            if (!s_rests.TryGetValue(m.Prefab, out var found))
            {
                var pivot = d.part != null ? d.part.FindModelTransform(d.pivotName) : null;
                s_rests[m.Prefab] = found = pivot != null ? pivot.localRotation : (Quaternion?)null;
            }
            if (!found.HasValue) return false;
            rest = found.Value;
            return true;
        }

        private static float Turned(Quaternion rest, Quaternion now) =>
            (float)PanelTurn.About(rest.x, rest.y, rest.z, rest.w, now.x, now.y, now.z, now.w);

        /* A saved panel's turn about its pivot, which the game keeps while the craft is not loaded and starts from when it is. */
        private static bool TrySavedTurn(PartStateModule m, ProtoPartSnapshot part, out float turned)
        {
            turned = 0;
            var node = Values(m, part);
            if (node == null || !TryRest(m, out var rest) || !TryQuaternion(node.GetValue("currentRotation"), out var now)) return false;
            turned = Turned(rest, now);
            return true;
        }

        /* A rotation as a save writes it, "(x, y, z, w)"; false for one that is not a turn. */
        private static bool TryQuaternion(string text, out Quaternion q)
        {
            q = Quaternion.identity;
            if (string.IsNullOrEmpty(text)) return false;
            var bits = text.Trim('(', ')', ' ').Split(',');
            if (bits.Length != 4) return false;
            var v = new float[4];
            for (int i = 0; i < 4; i++)
                if (!float.TryParse(bits[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || float.IsNaN(v[i]) || float.IsInfinity(v[i])) return false;
            q = new Quaternion(v[0], v[1], v[2], v[3]);
            float n = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            return n > 0.5f && n < 1.5f;
        }

        /* A saved lamp: on or off, its colour and its head's turn, each the module's default where the save leaves it out. False when the save has no such module. */
        public static bool TryLamp(PartStateModule m, ProtoPartSnapshot part, out bool on, out Color colour, out float turn, out float pitch)
        {
            on = false;
            colour = default;
            turn = pitch = 0f;
            var node = m.Kind == PartStateKind.Light ? Values(m, part) : null;
            if (node == null) return false;
            var prefab = (ModuleLight)m.Prefab;
            on = Flag(node, "isOn");
            float r = Number(node, "lightR", prefab.lightR), g = Number(node, "lightG", prefab.lightG), b = Number(node, "lightB", prefab.lightB);
            LightLook.Colour(ref r, ref g, ref b);
            colour = new Color(r, g, b);
            turn = Number(node, "rotationAngle", prefab.rotationAngle);
            pitch = Number(node, "pitchAngle", prefab.pitchAngle);
            return true;
        }

        /* A saved fairing: whether its shell stands, its sides and its sections from the base up, as the module loads them. False when the save has no such module. */
        public static bool TryFairing(PartStateModule m, ProtoPartSnapshot part, out bool standing, out float sides, out List<ProceduralFairings.FairingXSection> sections)
        {
            standing = false;
            sides = 0;
            sections = null;
            var node = m.Kind == PartStateKind.Fairing ? Values(m, part) : null;
            if (node == null) return false;
            sides = Number(node, "nArcs", ((ModuleProceduralFairing)m.Prefab).nArcs);
            sections = new List<ProceduralFairings.FairingXSection>();
            foreach (var x in node.GetNodes("XSECTION"))
            {
                float h = Number(x, "h", float.NaN), r = Number(x, "r", float.NaN);
                if (Finite(h) && Finite(r)) sections.Add(new ProceduralFairings.FairingXSection { h = h, r = r });
            }
            sections.Sort((a, b) => a.h.CompareTo(b.h));
            standing = node.GetValue("fsm") != FairingLook.DeployedState;
            return true;
        }

        /* Where a saved robotic part's moving half stood, as the module saves it from its transform. False when the save does not say. */
        public static bool TryServo(PartStateModule m, ProtoPartSnapshot part, out Vector3 at, out Quaternion turn)
        {
            at = default;
            turn = Quaternion.identity;
            var node = m.Kind == PartStateKind.Servo ? Values(m, part) : null;
            if (node == null || !SavedVector.TryParse(node.GetValue("servoTransformPosition"), out float px, out float py, out float pz)) return false;
            if (!ClampLook.TryParseTurn(node.GetValue("servoTransformRotation"), out float x, out float y, out float z, out float w)) return false;
            at = new Vector3(px, py, pz);
            turn = new Quaternion(x, y, z, w);
            return true;
        }

        private static float Number(ConfigNode node, string key, float otherwise) =>
            float.TryParse(node.GetValue(key), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && Finite(v) ? v : otherwise;

        /* A saved part's look, or false when the save does not say. */
        public static bool TryLook(PartStateModule m, ProtoPartSnapshot part, out float value)
        {
            value = 0;
            var node = Values(m, part);
            if (m.Kind == PartStateKind.Variant)
            {
                string chosen = !string.IsNullOrEmpty(part.moduleVariantName) ? part.moduleVariantName : node?.GetValue("selectedVariant");
                if (string.IsNullOrEmpty(chosen)) return false;
                value = ((ModulePartVariants)m.Prefab).GetVariantIndex(chosen);
                return true;
            }
            if (node == null) return false;
            switch (m.Kind)
            {
                case PartStateKind.Deployable:
                    switch (node.GetValue("deployState"))
                    {
                        case "EXTENDED": value = 1f; return true;
                        case "RETRACTED": return true;
                        case "BROKEN": value = PartStateHistory.Broken; return true;
                        default: return TryPosition(node, "storedAnimationTime", out value);
                    }
                case PartStateKind.Wheel:
                    if (TryPosition(node, "position", out value)) return true;
                    float down = ((ModuleWheels.ModuleWheelDeployment)m.Prefab).deployedPosition;
                    string state = node.GetValue("stateString");
                    value = state == "Deployed" ? down : 1f - down;
                    return state == "Deployed" || state == "Retracted";
                case PartStateKind.Animate:
                    return TryPosition(node, "animTime", out value);
                case PartStateKind.Throttle:
                    return TryPosition(node, "animState", out value);
                case PartStateKind.Clamp:
                    /* The game holds the clip at its start on a clamp that has a craft to hold, and at its end on one that stands alone. */
                    var pv = part.pVesselRef;
                    bool alone = pv?.protoPartSnapshots != null && pv.protoPartSnapshots.IndexOf(part) == pv.rootIndex;
                    value = ClampLook.Of(!alone, 1f);
                    return true;
                case PartStateKind.AnimationGroup:
                    if (!bool.TryParse(node.GetValue("isDeployed"), out bool deployed)) return false;
                    value = deployed ? 1f : 0f;
                    return true;
                case PartStateKind.Ladder:
                    if (!node.HasValue("StateName")) return false;
                    value = LadderPosition(node.GetValue("StateName"));
                    return true;
                case PartStateKind.Chute:
                    string saved = node.GetValue("persistentState");
                    if (string.IsNullOrEmpty(saved) || !Enum.IsDefined(typeof(ModuleParachute.deploymentStates), saved)) return false;
                    /* A craft out of the scene is not opening anything, and on rails the game saves the clip's time as 0. */
                    value = ChuteLook.Of((int)Enum.Parse(typeof(ModuleParachute.deploymentStates), saved), 1f);
                    return true;
                case PartStateKind.Shroud:
                    var j = (ModuleJettison)m.Prefab;
                    bool attached = false;
                    if (part.attachNodes != null)
                        foreach (var a in part.attachNodes) attached |= a != null && a.id == j.bottomNodeName && a.partIdx >= 0;
                    value = ShroudLook.Of(Flag(node, "isJettisoned"), Flag(node, "shroudHideOverride"), j.ignoreNodes, attached);
                    return true;
                case PartStateKind.Structure:
                    var n = (ModuleStructuralNode)m.Prefab;
                    bool held = false;
                    if (part.attachNodes != null && n.attachNodeNames != null)
                        foreach (var id in n.attachNodeNames.Split(','))
                            foreach (var a in part.attachNodes) held |= a != null && a.id == id.Trim() && a.partIdx >= 0;
                    /* Missing from the save, visibility is the module's default of visible. */
                    bool visible = !node.HasValue("visibilityState") || Flag(node, "visibilityState");
                    value = StructureLook.Of(StructureLook.IsShown(visible, n.spawnManually, Flag(node, "spawnState"), held, n.reverseVisibility));
                    return true;
                default:
                    return false;
            }
        }

        /* Where a saved part's suspension held it, or false when the save does not say. */
        public static bool TryPlace(PartStateModule m, ProtoPartSnapshot part, out Vector3 at)
        {
            at = default;
            if (m.Kind != PartStateKind.Suspension) return false;
            if (!SavedVector.TryParse(Values(m, part)?.GetValue("suspensionPos"), out float x, out float y, out float z)) return false;
            at = new Vector3(x, y, z);
            return at != Unset;
        }

        /*
         * A saved clamp's stretch, as the game puts it back on a landed load:
         * its height and its tower's saved turn. False when the save does not say.
         */
        public static bool TryStretch(PartStateModule m, ProtoPartSnapshot part, out float height, out Quaternion turn)
        {
            height = 0;
            turn = Quaternion.identity;
            var node = m.Kind == PartStateKind.Clamp ? Values(m, part) : null;
            if (node == null || !float.TryParse(node.GetValue("height"), NumberStyles.Float, CultureInfo.InvariantCulture, out height)
                || float.IsNaN(height) || float.IsInfinity(height) || height <= 0) return false;
            if (!ClampLook.TryParseTurn(node.GetValue("towerRot"), out float x, out float y, out float z, out float w)) return false;
            turn = new Quaternion(x, y, z, w);
            return true;
        }

        private static bool Flag(ConfigNode node, string key) => bool.TryParse(node.GetValue(key), out bool on) && on;

        private static bool TryPosition(ConfigNode node, string key, out float value)
        {
            if (!float.TryParse(node.GetValue(key), NumberStyles.Float, CultureInfo.InvariantCulture, out value) || float.IsNaN(value)) return false;
            value = Mathf.Clamp01(value);
            return true;
        }

        /* The module's own values in the save: at its place on the prefab, or the first of its name when mods have moved it. */
        private static ConfigNode Values(PartStateModule m, ProtoPartSnapshot part)
        {
            var modules = part.modules;
            if (modules == null) return null;
            if (m.Index < modules.Count && modules[m.Index].moduleName == m.Name) return modules[m.Index].moduleValues;
            foreach (var s in modules) if (s.moduleName == m.Name) return s.moduleValues;
            return null;
        }

        /* The poses a copy of `info`'s model can take, before anything is stripped from it. */
        public static void AddPoses(AvailablePart info, uint part, GameObject copy, List<PartPose> into)
        {
            var modules = Of(info);
            if (modules.Length == 0) return;
            Component[] animations = null;
            foreach (var m in modules)
            {
                if (m.Kind == PartStateKind.Engine) continue;
                GameObject root = null;
                if (m.Sample != null)
                {
                    if (animations == null) animations = copy.GetComponentsInChildren(s_animation, true);
                    if (m.AnimationAt >= animations.Length) continue;
                    root = animations[m.AnimationAt].gameObject;
                }
                into.Add(new PartPose(part, m, copy.transform, root));
            }
        }
    }

    /* One recorded look on one part of a stand-in. */
    internal sealed class PartPose
    {
        private static readonly Dictionary<long, Material> s_materials = new Dictionary<long, Material>();
        /* The prefab's material behind each one made here, so changing back and forth makes no more. */
        private static readonly Dictionary<Material, Material> s_originals = new Dictionary<Material, Material>();
        private static bool s_warned;

        public readonly uint Part;
        public readonly PartStateModule Module;
        private readonly Transform _model;
        private readonly GameObject _animated;
        private readonly GameObject _breaks;
        private float _shown = float.NaN;
        /* What turns to follow the Sun, and how it stands before it has turned; null for a part that does not. */
        private readonly Transform _pivot;
        private readonly Quaternion _rest;
        private readonly float _turnSpeed, _turnOffset;
        private double _openSince = double.NegativeInfinity;
        private PanelTurn _turn;
        /* The turn the game gave the panel at the instant shown, NaN where nothing was recorded. */
        private float _recordedTurn = float.NaN;
        private bool _sayPending;
        /* A parachute's canopy and cap, which way the canopy faces, and how far it leans once open. */
        private readonly Transform _canopy, _cap;
        private readonly bool _invert;
        private float _mostSpread;
        /* What a suspension moves, and where it was last put; null for a part with none. */
        private readonly Transform _suspended;
        private Vector3 _place;
        private bool _placed;
        /* A shroud's meshes, one for each of the module's names, and those its last hiding switched off. */
        private readonly List<GameObject> _shrouds;
        private readonly List<GameObject> _hid = new List<GameObject>();
        /* A structural node's mesh, as the part finds it by name. */
        private readonly GameObject _structure;
        /* A fairing's model, which its shell hangs from as the game builds it, the panels built for the shape last shown, and the variant they wear. */
        private readonly Transform _fairingModel;
        private readonly List<GameObject> _panels;
        private readonly List<bool> _caps;
        private string _fairingKey;
        private int _fairingVariant = -1;
        private ModulePartVariants _fairingVariants;
        private static readonly Dictionary<string, Material[]> s_fairingMaterials = new Dictionary<string, Material[]>();
        /* A robotic part's moving half or a control surface, and where it was last put. */
        private readonly Transform _moving;
        private Vector3 _movingAt;
        private Quaternion _movingTurn;
        private bool _movingSet;
        /* A lamp's lights as the prefab sets them up, its lens and flare, and the head a player turns, as ModuleLight finds them. */
        private readonly List<Lamp> _lamps;
        private readonly Renderer _lens, _flare;
        private readonly Transform _head, _headTurn, _headPitch;
        private readonly string _turnAxis, _pitchAxis;
        private Color _colour = new Color(LightLook.DefaultChannel, LightLook.DefaultChannel, LightLook.DefaultChannel);
        private bool _lampsOn;
        private static readonly int EmissiveColorId = Shader.PropertyToID("_EmissiveColor");
        private static readonly int TintColorId = Shader.PropertyToID("_TintColor");
        /* A launch clamp's girder, the top it turns about and its foot, the girder's unstretched length and the stretch last put on it. */
        private readonly Transform _girder, _girderTop, _foot;
        private readonly float _unstretched;
        private float _height = float.NaN;
        private Quaternion _standing;
        private static readonly int MainTex = Shader.PropertyToID("_MainTex");
        private static readonly int MainTexSt = Shader.PropertyToID("_MainTex_ST");
        private static MaterialPropertyBlock s_block;

        public PartPose(uint part, PartStateModule module, Transform model, GameObject animated)
        {
            Part = part;
            Module = module;
            _model = model;
            _animated = animated;
            if (module.Prefab is ModuleProceduralFairing)
            {
                _fairingModel = model;
                _panels = new List<GameObject>();
                _caps = new List<bool>();
                return;
            }
            if (module.Prefab is ModuleParachute c)
            {
                foreach (var t in model.GetComponentsInChildren<Transform>(true))
                {
                    if (_canopy == null && t.name == c.canopyName) _canopy = t;
                    if (_cap == null && t.name == c.capName) _cap = t;
                }
                _invert = c.invertCanopy;
                /* Packed, as the game starts every chute before its state is known. */
                if (_cap != null) _cap.gameObject.SetActive(true);
                if (_canopy != null) _canopy.gameObject.SetActive(false);
                return;
            }
            if (module.Prefab is ModuleJettison j)
            {
                _shrouds = new List<GameObject>();
                foreach (var name in j.jettisonName.Split(','))
                    foreach (var t in model.GetComponentsInChildren<Transform>(true))
                        if (t.name == name.Trim()) _shrouds.Add(t.gameObject);
                return;
            }
            if (module.Prefab is ModuleLight l)
            {
                _lamps = new List<Lamp>();
                foreach (var light in model.GetComponentsInChildren<Light>(true))
                    if (light.transform.name == l.lightName) _lamps.Add(new Lamp(light, l.part != null && l.part.partInfo != null ? l.part.partInfo.name : "?"));
                _lens = !string.IsNullOrEmpty(l.lightMeshRendererName) ? NamedRenderer(model, l.lightMeshRendererName) : null;
                if (_lens == null)
                    foreach (var r in model.GetComponentsInChildren<Renderer>(true))
                        if (r is MeshRenderer || r is SkinnedMeshRenderer) { _lens = r; break; }
                _flare = NamedRenderer(model, l.flareRendererName);
                if (_flare == null)
                {
                    int fx = LayerMask.NameToLayer("TransparentFX");
                    foreach (var t in model.GetComponentsInChildren<Transform>(true))
                        if (t.gameObject.layer == fx && t.GetComponent<MeshRenderer>() != null) { _flare = t.GetComponent<MeshRenderer>(); break; }
                }
                _head = Named(model, l.movementTransformName);
                if (l.movementRotateTransformName == l.movementPitchTransformName) _head = Named(model, l.movementRotateTransformName);
                if (_head == null)
                {
                    _headTurn = Named(model, l.movementRotateTransformName);
                    _headPitch = Named(model, l.movementPitchTransformName);
                }
                _turnAxis = l.rotateAxisName;
                _pitchAxis = l.pitchAxisName;
                return;
            }
            if (module.Prefab is ModuleStructuralNode n)
            {
                _structure = Named(model, n.rootObject)?.gameObject;
                return;
            }
            if (module.Prefab is LaunchClamp lc)
            {
                _girder = Named(model, lc.trf_towerStretch_name);
                _girderTop = Named(model, lc.trf_towerPivot_name);
                _foot = Named(model, lc.trf_anchor_name);
                /* In the part's own metres, as the game measures it before stretching: the copy may hang from a shrunk model. */
                var space = model.parent != null ? model.parent : model;
                if (_girder != null && _foot != null && _girderTop != null)
                    _unstretched = Vector3.Distance(space.InverseTransformPoint(_foot.position), space.InverseTransformPoint(_girder.position));
                return;
            }
            string movingName = module.Prefab is Expansions.Serenity.BaseServo sv ? sv.servoTransformName
                : module.Prefab is ModuleControlSurface cs ? cs.transformName : null;
            if (movingName != null)
            {
                foreach (var t in model.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name != movingName) continue;
                    _moving = t;
                    break;
                }
                return;
            }
            if (module.Prefab is ModuleWheels.ModuleWheelSuspension s)
            {
                foreach (var t in model.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name != s.suspensionTransformName) continue;
                    _suspended = t;
                    break;
                }
                return;
            }
            if (module.Prefab is ModuleDeployablePart d)
            {
                string name = string.IsNullOrEmpty(d.breakName) ? d.pivotName : d.breakName;
                foreach (var t in model.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name != name) continue;
                    _breaks = t.gameObject;
                    break;
                }
                if (!d.isTracking || d.trackingMode != ModuleDeployablePart.TrackingMode.SUN) return;
                foreach (var t in model.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name != d.pivotName) continue;
                    _pivot = t;
                    _rest = t.localRotation;
                    _turnSpeed = d.trackingSpeed;
                    _turnOffset = d.TrackingAlignmentOffset;
                    break;
                }
            }
        }

        public bool FollowsSun => _pivot != null;

        public bool Shines => _lamps != null;

        private static Renderer NamedRenderer(Transform model, string name)
        {
            var t = Named(model, name);
            return t != null ? t.GetComponent<MeshRenderer>() : null;
        }

        /* One of a lamp's lights as the prefab has it; the stand-in's own is made once its copy has been stripped. */
        private sealed class Lamp
        {
            public readonly Transform At;
            private readonly LightType _type;
            private readonly float _range, _spotAngle, _builtIntensity;
            private readonly string _part;
            private float _saidAt = float.NegativeInfinity;
            private readonly LightShadows _shadows;
            private readonly LightRenderMode _mode;
            private Light _made;

            public Lamp(Light from, string part)
            {
                At = from.transform;
                _part = part;
                _type = from.type;
                _range = from.range;
                _spotAngle = from.spotAngle;
                _builtIntensity = from.intensity;
                _shadows = from.shadows;
                _mode = from.renderMode;
            }

            /* Lights only `layer`, at `scale` of its reach for a model shrunk by as much. */
            public void Set(bool on, Color colour, int layer, float scale)
            {
                if (At == null) return;
                if (_made == null)
                {
                    if (!on) return;
                    _made = At.gameObject.AddComponent<Light>();
                    _made.enabled = false;
                    _made.type = _type;
                    _made.spotAngle = _spotAngle;
                    _made.intensity = LightLook.Intensity;
                    _made.shadows = _shadows;
                    _made.renderMode = _mode;
                    PastLamps.Add(_made);
                }
                if (on)
                {
                    _made.color = colour;
                    _made.range = _range * scale;
                    _made.cullingMask = 1 << layer;
                }
                _made.enabled = on;
                if (on) Say(layer, scale);
            }

            /* At most every 20 s of real time per lamp, what a picture of an earlier moment lights with. */
            private void Say(int layer, float scale)
            {
                float now = Time.realtimeSinceStartup;
                if (now - _saidAt < 20f) return;
                _saidAt = now;
                var c = _made.color;
                Debug.Log($"[Kerbcast][PICTURE] event=lamp-lit part={_part} light={At.name} type={_made.type} intensity={_made.intensity:F2} built={_builtIntensity:F2} "
                    + $"range={_made.range:F2} scale={scale:F3} spot={_made.spotAngle:F0} mode={_made.renderMode} shadows={_made.shadows} layer={layer} "
                    + $"colour={c.r:F2},{c.g:F2},{c.b:F2} active={At.gameObject.activeInHierarchy} pixelLights={QualitySettings.pixelLightCount}");
            }
        }

        /*
         * The lamp's lights on or off for one past render on `layer`, with
         * the model shrunk to `scale`. Off when the picture is not on a
         * layer of its own, so the present's scene is never lit by it.
         */
        public void Light(bool on, int layer, float scale)
        {
            if (_lamps == null) return;
            bool lit = on && layer >= 0 && !float.IsNaN(_shown) && LightLook.IsOn(_shown);
            if (!lit && !_lampsOn) return;
            _lampsOn = lit;
            for (int i = 0; i < _lamps.Count; i++) _lamps[i].Set(lit, _colour, layer, scale);
        }

        /* The lamp's colour and its head's turn as recorded. Whether anything changed. */
        public bool Shine(Color colour, float turn, float pitch)
        {
            if (_lamps == null) return false;
            bool changed = colour != _colour;
            _colour = colour;
            if (changed) Glow();
            LightLook.Axis(_turnAxis, turn, out float tx, out float ty, out float tz);
            LightLook.Axis(_pitchAxis, pitch, out float px, out float py, out float pz);
            var turned = Quaternion.Euler(tx, ty, tz);
            var pitched = Quaternion.Euler(px, py, pz);
            if (_head != null) changed |= Turn(_head, turned * pitched);
            if (_headTurn != null) changed |= Turn(_headTurn, turned);
            if (_headPitch != null) changed |= Turn(_headPitch, pitched);
            return changed;
        }

        private static bool Turn(Transform t, Quaternion to)
        {
            if (t.localRotation == to) return false;
            t.localRotation = to;
            return true;
        }

        /* The lens glows in the lamp's colour while it is on, and its flare shows, as ModuleLight sets them once it has come up. */
        private void Glow()
        {
            bool on = !float.IsNaN(_shown) && LightLook.IsOn(_shown);
            if (s_block == null) s_block = new MaterialPropertyBlock();
            if (_lens != null && _lens.sharedMaterial != null && _lens.sharedMaterial.HasProperty(EmissiveColorId))
            {
                _lens.GetPropertyBlock(s_block);
                s_block.SetColor(EmissiveColorId, on ? _colour : Color.black);
                _lens.SetPropertyBlock(s_block);
            }
            if (_flare != null && _flare.sharedMaterial != null && _flare.sharedMaterial.HasProperty(TintColorId))
            {
                _flare.GetPropertyBlock(s_block);
                s_block.SetColor(TintColorId, on ? Color.white : Color.black);
                _flare.SetPropertyBlock(s_block);
            }
        }

        public bool Stretches => _unstretched > 0;

        private static Transform Named(Transform model, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var t in model.GetComponentsInChildren<Transform>(true))
                if (t.name == name) return t;
            return null;
        }

        /*
         * Stands a clamp's tower on the ground as LaunchClamp.OnStart does:
         * the girder stretched to `height` and its lattice tiled along it,
         * the top and the foot turned by `turn`, the foot at the girder's
         * end. Whether anything changed.
         */
        public bool Stretch(float height, Quaternion turn)
        {
            if (!Stretches || (height == _height && turn == _standing)) return false;
            _height = height;
            _standing = turn;
            float scale = ClampLook.ScaleOf(height, _unstretched);
            _girder.localScale = new Vector3(1f, scale, 1f);
            _girderTop.localRotation = turn;
            _foot.localRotation = turn;
            var space = _model.parent != null ? _model.parent : _model;
            var end = space.InverseTransformPoint(_girder.position) - space.InverseTransformDirection(_girder.up).normalized * height;
            _foot.position = space.TransformPoint(end);
            TileLattice(scale);
            return true;
        }

        /* The game tiles the girder's own material along its stretch; a block per renderer does the same without a material of its own. */
        private void TileLattice(float scale)
        {
            var r = _girder.GetComponentInChildren<MeshRenderer>(true);
            var m = r != null ? r.sharedMaterial : null;
            if (m == null || !m.HasProperty(MainTex)) return;
            if (s_block == null) s_block = new MaterialPropertyBlock();
            r.GetPropertyBlock(s_block);
            var offset = m.mainTextureOffset;
            s_block.SetVector(MainTexSt, new Vector4(1f, scale, offset.x, offset.y));
            r.SetPropertyBlock(s_block);
        }

        public bool Suspends => _suspended != null;

        /* Puts the suspended part where the record has it. Whether anything changed. */
        public bool Place(Vector3 at)
        {
            if (_suspended == null || (_placed && at == _place)) return false;
            _place = at;
            _placed = true;
            _suspended.localPosition = at;
            return true;
        }

        public bool Fairs => _fairingModel != null;

        /* The look last shown, NaN before any. */
        public float Shown => _shown;

        /*
         * Builds the fairing's shell for a shape, as ModuleProceduralFairing
         * does in flight: its own panel code, run with the prefab's settings
         * and the recorded sides. Only when the shape has changed. True when
         * panels were built, which the model must then take in.
         */
        public bool Fairing(float sides, int count, float[] heights, float[] radii)
        {
            if (_fairingModel == null || count < 2 || !(sides >= 1)) return false;
            string key = FairingLook.KeyOf(sides, count, heights, radii);
            if (key == _fairingKey) return false;
            DropPanels();
            _fairingKey = key;
            var host = (ModuleProceduralFairing)Module.Prefab;
            var sections = new List<ProceduralFairings.FairingXSection>(count);
            for (int i = 0; i < count; i++) sections.Add(new ProceduralFairings.FairingXSection { h = heights[i], r = radii[i] });
            sections[count - 1].isLast = true;
            var looks = FairingMaterials(host, _fairingVariant, _fairingVariants);
            float was = host.nArcs;
            try
            {
                host.nArcs = sides;
                var panels = ProceduralFairings.FairingPanel.SetupPanelArray(Mathf.RoundToInt(sides), looks[0], looks[1], sections, host, host.capRadius);
                int perRing = Mathf.RoundToInt(sides);
                for (int i = 0; i < panels.Count; i++)
                {
                    var panel = panels[i];
                    panel.Spawn(_fairingModel);
                    panel.BuildMesh(true, i < perRing ? null : panels[i - perRing]);
                    panel.CleanUp();
                    if (panel.go == null) continue;
                    var r = panel.go.GetComponent<MeshRenderer>();
                    /* Spawn gives each panel a copy of its material; they share the one kept here instead. */
                    if (r != null)
                    {
                        var copy = r.sharedMaterial;
                        r.sharedMaterial = panel.isCap ? looks[1] : looks[0];
                        if (copy != null && copy != looks[0] && copy != looks[1]) UnityEngine.Object.Destroy(copy);
                        r.enabled = false;
                    }
                    panel.go.layer = _fairingModel.gameObject.layer;
                    _panels.Add(panel.go);
                    _caps.Add(panel.isCap);
                }
            }
            catch (Exception ex)
            {
                if (!s_warned) Debug.LogWarning($"[Kerbcast][PICTURE] a fairing of a stand-in could not be built: {ex}");
                s_warned = true;
                DropPanels();
                _fairingKey = key;
                return true;
            }
            finally { host.nArcs = was; }
            StandPanels();
            return true;
        }

        /* The variant chosen on the part, by its index on the part's ModulePartVariants; -1 for none. Whether the panels changed. */
        public bool DressFairing(int variant, ModulePartVariants variants)
        {
            if (_fairingModel == null || variant == _fairingVariant) return false;
            _fairingVariant = variant;
            _fairingVariants = variants;
            var looks = FairingMaterials((ModuleProceduralFairing)Module.Prefab, variant, variants);
            for (int i = 0; i < _panels.Count; i++)
            {
                var r = _panels[i] != null ? _panels[i].GetComponent<MeshRenderer>() : null;
                if (r != null) r.sharedMaterial = _caps[i] ? looks[1] : looks[0];
            }
            return _panels.Count > 0;
        }

        /* The panels built for the shape last shown. */
        public List<GameObject> Panels => _panels;

        /* Hidden at once, since Destroy waits for the end of the frame, and their meshes with them, which nothing else holds. */
        public void DropPanels()
        {
            if (_panels == null) return;
            foreach (var go in _panels)
            {
                if (go == null) continue;
                go.SetActive(false);
                var mf = go.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null) UnityEngine.Object.Destroy(mf.sharedMesh);
                UnityEngine.Object.Destroy(go);
            }
            _panels.Clear();
            _caps.Clear();
            _fairingKey = null;
        }

        private void StandPanels()
        {
            bool standing = !float.IsNaN(_shown) && FairingLook.IsStanding(_shown);
            foreach (var go in _panels) if (go != null && go.activeSelf != standing) go.SetActive(standing);
        }

        /*
         * The shell's and the nose cap's materials as the module makes them in
         * flight from its textures, with a variant's textures and shader on the
         * shell as ApplyVariantToPanel puts them. One pair for each part type
         * and variant, shared by every stand-in.
         */
        private static Material[] FairingMaterials(ModuleProceduralFairing host, int variant, ModulePartVariants variants = null)
        {
            var chosen = variants?.variantList != null && variant >= 0 && variant < variants.variantList.Count ? variants.variantList[variant] : null;
            string key = (host.part != null && host.part.partInfo != null ? host.part.partInfo.name : host.TextureURL) + "|" + (chosen != null ? chosen.Name : "");
            if (s_fairingMaterials.TryGetValue(key, out var known) && known[0] != null && known[1] != null) return known;
            var shell = new Material(Resources.Load("Procedural/FairingsFlightMat") as Material);
            var cap = new Material(shell);
            Dress(shell, host.TextureURL, host.TextureNormalURL);
            Dress(cap, host.CapTextureURL, host.CapTextureNormalURL);
            if (chosen != null)
            {
                string texture = chosen.GetExtraInfoValue("FairingsTextureURL"), normals = chosen.GetExtraInfoValue("FairingsNormalURL");
                string shader = chosen.GetExtraInfoValue("shaderName");
                if (string.IsNullOrEmpty(texture)) { texture = host.TextureURL; normals = host.TextureNormalURL; }
                var found = Shader.Find(string.IsNullOrEmpty(shader) ? "KSP/Bumped Specular Opaque (Cutoff)" : shader);
                if (found != null) shell.shader = found;
                shell.mainTexture = GameDatabase.Instance.GetTexture(texture, false);
                shell.SetTexture("_BumpMap", GameDatabase.Instance.GetTexture(normals, false));
                chosen.UpdateMaterialFromExtraInfo(shell);
            }
            return s_fairingMaterials[key] = new[] { shell, cap };
        }

        private static void Dress(Material m, string texture, string normals)
        {
            if (string.IsNullOrEmpty(texture)) return;
            m.mainTexture = GameDatabase.Instance.GetTexture(texture, false);
            if (!string.IsNullOrEmpty(normals))
            {
                m.SetTexture("_BumpMap", GameDatabase.Instance.GetTexture(normals, true));
                var bumped = Shader.Find("KSP/Bumped Specular Opaque (Cutoff)");
                if (bumped != null) m.shader = bumped;
            }
            else
            {
                var plain = Shader.Find("KSP/Specular Opaque (Cutoff)");
                if (plain != null) m.shader = plain;
            }
        }

        public bool Moves => _moving != null;

        /* Stands the moving half or surface as the record has it. Whether anything changed. */
        public bool Move(Vector3 at, Quaternion turn)
        {
            if (_moving == null || (_movingSet && at == _movingAt && turn == _movingTurn)) return false;
            _movingAt = at;
            _movingTurn = turn;
            _movingSet = true;
            _moving.localPosition = at;
            _moving.localRotation = turn;
            return true;
        }

        /* Puts the suspended part and a moving half or surface back after a clip of the same part has moved them, and hides a hidden shroud or structure again after a variant has shown it. */
        public void Settle()
        {
            if (_placed && _suspended != null) _suspended.localPosition = _place;
            if (_movingSet && _moving != null)
            {
                _moving.localPosition = _movingAt;
                _moving.localRotation = _movingTurn;
            }
            if (_shrouds != null && !float.IsNaN(_shown) && !ShroudLook.IsShown(_shown)) HideShroud();
            if (_structure != null && !float.IsNaN(_shown)) _structure.SetActive(StructureLook.IsShown(_shown));
            if (_fairingModel != null) StandPanels();
        }

        public bool Settles => _suspended != null || _moving != null || _shrouds != null || _structure != null || _fairingModel != null;

        private static bool IsOpen(float position) => position >= 1 - PartStateHistory.Tolerance && position <= 1;

        /* When the panel shown at `ut` came to be open: `from` starts the stretch it has stayed so, which may only be where the record starts. */
        public void NoteOpen(PartStateHistory states, float value, double from)
        {
            _openSince = from;
            if (!IsOpen(value) || double.IsNegativeInfinity(from)) return;
            double a = double.NegativeInfinity, b = double.PositiveInfinity;
            if (states.TryRead(Part, Module.Index, StateChannel.Look, from - 0.01, out float before, ref a, ref b) && IsOpen(before))
                _openSince = double.NegativeInfinity;
        }

        /* The turn recorded for the instant shown, or NaN for none: it wins over the one worked out from the Sun. */
        public void NoteRecordedTurn(float degrees) => _recordedTurn = degrees;

        /* Turns the panel as it stood at `ut`, with the Sun along `sun` in world axes and the model already placed. */
        public void Turn(Vector3 sun, double ut)
        {
            if (_pivot == null || float.IsNaN(_shown) || _shown == PartStateHistory.Broken) return;
            double before = _turn.Degrees;
            if (!float.IsNaN(_recordedTurn)) _turn.Recorded(_recordedTurn, ut);
            else if (IsOpen(_shown))
            {
                var parent = _pivot.parent;
                var local = Quaternion.Inverse(_rest) * (parent != null ? parent.InverseTransformDirection(sun) : sun);
                _turn.Open(_turnOffset + Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg, _openSince, _turnSpeed, ut);
            }
            else _turn.Moving(_shown, ut);
            /* At rest the pivot is left to the clip that opens the panel. */
            if (before != 0 || _turn.Degrees != 0) _pivot.localRotation = _rest * Quaternion.Euler(0f, (float)_turn.Degrees, 0f);
            if (!_sayPending) return;
            _sayPending = false;
            SayPosed(_shown);
        }

        private const float PosedLogEveryS = 5f;
        private float _posedSaidAt = float.NegativeInfinity;

        /* What a stand-in's animated part was posed to, at most every PosedLogEveryS for each part, and always once it reaches an end. */
        private void SayPosed(float value)
        {
            float now = Time.realtimeSinceStartup;
            bool end = value <= 0f || value >= 1f;
            if (!end && now - _posedSaidAt < PosedLogEveryS) return;
            _posedSaidAt = now;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string pivot = _pivot != null
                ? $"{_pivot.name} turn={_turn.Degrees.ToString("F1", inv)} open={IsOpen(value)} turnFrom={(float.IsNaN(_recordedTurn) ? "sun" : "record")}"
                : "none";
            Debug.Log($"[Kerbcast][PICTURE] event=part-posed part={Part} module={Module.Name} kind={Module.Kind} value={value.ToString("F3", inv)} "
                + $"clipOn={(_animated != null ? _animated.name : "none")} clipS={Module.Length.ToString("F2", inv)} pivot={pivot}");
        }

        public bool ShowsCanopy => _canopy != null && ChuteLook.CanopyShown(_shown);

        /* The most a parachute leans from the others of its group once open, in degrees. */
        public void Lean(float most) => _mostSpread = most;

        /* Where a canopy hangs from: its part, in world axes. */
        public Vector3 Anchor => (_model.parent != null ? _model.parent : _model).position;

        /*
         * Turns a shown canopy as the game does: facing along `drag`, the way
         * its part moves through the air in world axes, leaning away from the
         * craft's centre of mass `com` by its share of the spread. The model
         * is already placed.
         */
        public void FaceAir(Vector3 drag, Vector3 com)
        {
            if (!ShowsCanopy) return;
            var part = _model.parent != null ? _model.parent : _model;
            float lean = ChuteLook.Spread(_mostSpread, _shown);
            var up = part.forward;
            if (lean > 0 && (com - part.position).sqrMagnitude > 1e-6f) up = com - part.position;
            _canopy.rotation = Quaternion.LookRotation(_invert ? -drag : drag, up);
            if (lean > 0) _canopy.Rotate(lean, 0f, 0f, Space.Self);
        }

        /* Whether anything changed. */
        public bool Show(float value)
        {
            if (value == _shown || _model == null) return false;
            float before = _shown;
            _shown = value;
            try
            {
                if (Module.Kind == PartStateKind.Variant)
                {
                    ShowVariant((int)value);
                    return true;
                }
                if (Module.Kind == PartStateKind.Chute)
                {
                    ShowChute(value);
                    return true;
                }
                if (Module.Kind == PartStateKind.Shroud)
                {
                    ShowShroud(value);
                    return true;
                }
                if (Module.Kind == PartStateKind.Light)
                {
                    Glow();
                    return true;
                }
                if (Module.Kind == PartStateKind.Fairing)
                {
                    StandPanels();
                    return true;
                }
                if (Module.Kind == PartStateKind.Structure)
                {
                    if (_structure != null) _structure.SetActive(StructureLook.IsShown(value));
                    return true;
                }
                bool broken = value == PartStateHistory.Broken;
                if (_breaks != null && (broken || before == PartStateHistory.Broken)) _breaks.SetActive(!broken);
                /* Short of the very end, which a looping clip takes for its start. */
                if (!broken && _animated != null) Module.Sample(_animated, Mathf.Min(value, 0.9999f) * Module.Length);
                /* A panel that follows the Sun is logged once its turn is put on too (Turn). */
                if (_pivot != null) _sayPending = true;
                else SayPosed(value);
            }
            catch (Exception ex)
            {
                if (!s_warned) Debug.LogWarning($"[Kerbcast][PICTURE] {Module.Name} of a stand-in could not be posed: {ex}");
                s_warned = true;
            }
            return true;
        }

        private void ShowChute(float look)
        {
            bool open = ChuteLook.CanopyShown(look);
            if (_cap != null) _cap.gameObject.SetActive(ChuteLook.CapShown(look));
            if (_canopy != null) _canopy.gameObject.SetActive(open);
            if (!open || _animated == null) return;
            if (ChuteLook.Opening(look, out float through)) Module.SampleOpen(_animated, Mathf.Min(through, 0.9999f) * Module.OpenLength);
            else Module.Sample(_animated, Mathf.Min(through, 0.9999f) * Module.Length);
        }

        /*
         * Hidden, every mesh the module names goes off; shown, those the
         * hiding switched off come back, so the one the part's variant chose
         * is the one seen.
         */
        private void ShowShroud(float look)
        {
            if (_shrouds == null) return;
            if (!ShroudLook.IsShown(look))
            {
                HideShroud();
                return;
            }
            foreach (var go in _hid) if (go != null) go.SetActive(true);
            _hid.Clear();
        }

        private void HideShroud()
        {
            foreach (var go in _shrouds)
            {
                if (go == null || !go.activeSelf) continue;
                go.SetActive(false);
                _hid.Add(go);
            }
        }

        /* As the game applies a variant, to shared copies of the prefab's materials and without its events. */
        private void ShowVariant(int index)
        {
            var variants = ((ModulePartVariants)Module.Prefab).variantList;
            if (index < 0 || index >= variants.Count) return;
            var variant = variants[index];
            variant.UpdateModel(_model);
            if (variant.Materials == null || variant.Materials.Count == 0) return;
            foreach (var r in _model.GetComponentsInChildren<Renderer>(true))
            {
                var materials = r.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < materials.Length; i++)
                {
                    var from = materials[i];
                    if (from == null || Has(from.name, "flag") || Has(from.name, "auto truss")) continue;
                    foreach (var look in variant.Materials)
                    {
                        if (look == null || !from.name.StartsWith(look.name, StringComparison.Ordinal)) continue;
                        materials[i] = Material(from, look);
                        changed = true;
                    }
                }
                if (changed) r.sharedMaterials = materials;
            }
        }

        private static bool Has(string name, string word) => name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;

        private static Material Material(Material from, Material look)
        {
            if (s_originals.TryGetValue(from, out var original) && original != null) from = original;
            long key = ((long)from.GetInstanceID() << 32) | (uint)look.GetInstanceID();
            if (s_materials.TryGetValue(key, out var made) && made != null) return made;
            made = new Material(from) { name = from.name, shader = look.shader };
            made.CopyPropertiesFromMaterial(look);
            s_originals[made] = from;
            return s_materials[key] = made;
        }
    }
}
