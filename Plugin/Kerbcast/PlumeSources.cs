using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kerbcast
{
    /*
     * The particle effects the game draws an engine's exhaust with, read from
     * its part prefab: the EFFECTS of a ModuleEnginesFX, or the running and
     * power groups of the part's own fx lines under a ModuleEngines. Additive
     * particles are its flame (Of), and particle systems that are not are its
     * smoke (SmokeOf). Read once per engine type.
     */
    internal static class PlumeSources
    {
        private const string Tag = "[Kerbcast][PICTURE]";
        private static readonly int TintColorId = Shader.PropertyToID("_TintColor");
        private const int TextureSample = 32;
        private static readonly Dictionary<Texture, Color> s_textures = new Dictionary<Texture, Color>();

        /*
         * The look of `engine`'s flame on `prefab`. Null when the game draws it
         * with effects this cannot read, so a plain look stands in; a look
         * that draws nothing for an engine whose effects are smoke alone.
         */
        public static PlumeLook Of(Part prefab, ModuleEngines engine, out string said)
        {
            var sources = new List<PlumeSource>();
            bool unknown = false;
            if (engine is ModuleEnginesFX fx) FromEffects(prefab, fx, sources, ref unknown);
            else FromGroups(prefab, engine, sources, ref unknown);
            var look = new PlumeLook(sources);
            if (!look.Draws && (unknown || sources.Count == 0))
            {
                said = sources.Count == 0 ? "no particle effects of the game's kinds" : "drawn with effects of another kind";
                return null;
            }
            said = Describe(sources);
            return look;
        }

        /* The smoke effects of `engine` on `prefab`, and what of them could not be read, for the log. */
        public static List<SmokeSpec> SmokeOf(Part prefab, ModuleEngines engine, out string said)
        {
            var found = new List<SmokeSpec>();
            var notes = new List<string>();
            if (engine is ModuleEnginesFX fx)
            {
                foreach (var effect in prefab.GetComponents<EffectBehaviour>())
                {
                    if (effect == null || string.IsNullOrEmpty(effect.effectName)) continue;
                    PlumeInput input;
                    if (effect.effectName == fx.powerEffectName) input = PlumeInput.Thrust;
                    else if (effect.effectName == fx.runningEffectName || effect.effectName == fx.directThrottleEffectName) input = PlumeInput.Throttle;
                    else continue;
                    switch (effect)
                    {
                        case PrefabParticleFX p when !p.oneShot:
                            AddPrefab(found, notes, input, p.prefabName, p.transformName, false, p.localOffset, p.localRotation, p.localScale, p.emission, p.energy);
                            break;
                        case PrefabMultiParticleFX p when !p.oneShot:
                            AddPrefab(found, notes, input, p.prefabName, p.transformName, true, p.localOffset, p.localRotation, p.localScale, p.emission, p.energy);
                            break;
                        case ModelMultiParticleFX m:
                            if (OldSmoke(m.modelName)) notes.Add($"{m.modelName}: smoke of the game's older particles is not drawn");
                            break;
                        case ModelParticleFX m:
                            if (OldSmoke(m.modelName)) notes.Add($"{m.modelName}: smoke of the game's older particles is not drawn");
                            break;
                    }
                }
            }
            else if (prefab.fxGroups != null)
            {
                foreach (var g in prefab.fxGroups)
                {
                    if (g == null || (g.name != "running" && g.name != "power")) continue;
                    foreach (var ps in g.fxEmittersNewSystem)
                    {
                        if (ps == null) continue;
                        var source = SmokeFrom(ps, ps.name, g.name == "running" ? PlumeInput.LegacyRunning : PlumeInput.LegacyPower, null, null, Vector3.one, true, out var material, notes);
                        if (source == null) continue;
                        found.Add(new SmokeSpec
                        {
                            Source = source,
                            Material = material,
                            PartAt = prefab.transform.InverseTransformPoint(ps.transform.position),
                            PartTurn = Quaternion.Inverse(prefab.transform.rotation) * ps.transform.rotation,
                        });
                    }
                }
            }
            var parts = new List<string>();
            foreach (var f in found) parts.Add(Describe(f));
            parts.AddRange(notes);
            said = string.Join("; ", parts);
            return found;
        }

        private static void AddPrefab(List<SmokeSpec> into, List<string> notes, PlumeInput input, string name, string transform, bool every,
            Vector3 offset, Vector4 turn, Vector3 scale, FXCurve emission, FXCurve energy)
        {
            var prefab = string.IsNullOrEmpty(name) ? null : Resources.Load("Effects/" + name) as GameObject;
            var ps = prefab != null ? prefab.GetComponentInChildren<ParticleSystem>(true) : null;
            if (ps == null || string.IsNullOrEmpty(transform)) return;
            var source = SmokeFrom(ps, name, input, emission, energy, scale, false, out var material, notes);
            if (source == null) return;
            into.Add(new SmokeSpec
            {
                Source = source,
                Material = material,
                Transform = transform,
                Every = every,
                PartAt = offset,
                PartTurn = Quaternion.AngleAxis(turn.w, turn),
            });
        }

        /* Whether an effect of the game's older particles draws smoke, which is left out: no stock engine has one. */
        private static bool OldSmoke(string name)
        {
            var model = string.IsNullOrEmpty(name) ? null : GameDatabase.Instance.GetModelPrefab(name);
            var e = model != null ? model.GetComponentInChildren<KSPParticleEmitter>(true) : null;
            return e != null && e.material != null && e.material.shader != null && e.material.shader.name.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) < 0;
        }

        /*
         * A smoke particle system as the game runs it: null for one that adds
         * light, which is flame, or that cannot be drawn from history. What
         * it has that is not drawn goes into `notes`. A part's own fx group
         * takes its life and size as FXGroup.begin does.
         */
        private static SmokeSource SmokeFrom(ParticleSystem ps, string name, PlumeInput input, FXCurve emission, FXCurve energy, Vector3 scale, bool group,
            out Material material, List<string> notes)
        {
            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            material = renderer != null ? renderer.sharedMaterial : null;
            if (material == null || material.shader == null) return null;
            if (material.shader.name.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            var main = ps.main;
            if (main.simulationSpace != ParticleSystemSimulationSpace.World)
            {
                notes.Add($"{name}: smoke that moves with its engine is not drawn");
                return null;
            }
            var s = new SmokeSource { Name = name, Input = input, Emission = Curve(emission), Energy = Curve(energy) };
            TintOf(ps, material, s, name, notes);
            s.Scale = main.scalingMode == ParticleSystemScalingMode.Shape ? 1
                : MeanScale(Vector3.Scale(main.scalingMode == ParticleSystemScalingMode.Hierarchy ? ps.transform.lossyScale : ps.transform.localScale, scale));
            var life = main.startLifetime;
            var size = main.startSize;
            if (group)
            {
                float top = Mathf.Max(life.constantMax, life.constantMin), sizeTop = Mathf.Max(size.constantMax, size.constantMin);
                s.LifeMax = top;
                s.LifeMin = top - Mathf.Abs(life.constantMax - life.constantMin);
                s.SizeMax = sizeTop;
                s.SizeMin = sizeTop - Mathf.Abs(size.constantMax - size.constantMin);
                Range(ps.emission.rateOverTime, out double lo, out double hi);
                s.Rate = 0.5 * (lo + hi);
            }
            else
            {
                s.LifeMin = life.constantMin;
                s.LifeMax = life.constantMax;
                Range(size, out s.SizeMin, out s.SizeMax);
                s.Rate = ps.emission.rateOverTime.constant;
            }
            if (ps.emission.burstCount > 0) notes.Add($"{name}: bursts are not drawn");
            if (Mean(ps.emission.rateOverDistance, 0.5f) > 0) notes.Add($"{name}: emission by distance is left out");
            Range(main.startSpeed, out s.SpeedMin, out s.SpeedMax);
            Range(main.startRotation, out s.TurnMin, out s.TurnMax);
            s.Flip = main.flipRotation;

            var shape = ps.shape;
            if (shape.enabled)
            {
                s.ShapeAt = D(shape.position);
                var q = Quaternion.Euler(shape.rotation);
                s.ShapeTurn = new DQuat(q.x, q.y, q.z, q.w);
                s.Radius = Mathf.Abs(shape.radius);
                s.RadiusThickness = shape.radiusThickness;
                s.AngleDeg = shape.angle;
                s.Length = shape.length;
                switch (shape.shapeType)
                {
                    case ParticleSystemShapeType.Cone:
                        s.Cone = true;
                        break;
                    case ParticleSystemShapeType.ConeVolume:
                        s.Cone = s.Volume = true;
                        break;
                    case ParticleSystemShapeType.Circle:
                        break;
                    default:
                        notes.Add($"{name}: its {shape.shapeType} shape is drawn as a disc");
                        break;
                }
            }

            var force = ps.forceOverLifetime;
            if (force.enabled)
            {
                if (force.space == ParticleSystemSimulationSpace.World) notes.Add($"{name}: a force in the world's axes is left out");
                else
                {
                    Range(force.x, out double x0, out double x1);
                    Range(force.y, out double y0, out double y1);
                    Range(force.z, out double z0, out double z1);
                    s.ForceMin = new DVec3(x0, y0, z0);
                    s.ForceMax = new DVec3(x1, y1, z1);
                }
            }
            var limit = ps.limitVelocityOverLifetime;
            if (limit.enabled)
            {
                if (limit.separateAxes) notes.Add($"{name}: a speed limit by axis is left out");
                else
                {
                    s.Limit = Mean(limit.limit, 0.5f);
                    s.Dampen = limit.dampen;
                }
                if (Mean(limit.drag, 0.5f) != 0) notes.Add($"{name}: drag is left out");
            }
            var velocity = ps.velocityOverLifetime;
            if (velocity.enabled && (Mean(velocity.x, 0.5f) != 0 || Mean(velocity.y, 0.5f) != 0 || Mean(velocity.z, 0.5f) != 0))
                notes.Add($"{name}: a velocity over life is left out");
            if (ps.inheritVelocity.enabled) notes.Add($"{name}: velocity taken from the engine is left out");
            if (ps.noise.enabled) notes.Add($"{name}: noise is left out");
            if (ps.textureSheetAnimation.enabled) notes.Add($"{name}: its texture sheet is drawn whole");
            if (main.gravityModifier.constant != 0 || main.gravityModifier.constantMax != 0) notes.Add($"{name}: gravity is left out");

            var sizes = ps.sizeOverLifetime;
            if (sizes.enabled && !sizes.separateAxes)
                for (int k = 0; k < SmokeSource.Keys; k++)
                {
                    float f = (float)k / (SmokeSource.Keys - 1);
                    Bounds(sizes.size, f, out s.SizeLo[k], out s.SizeHi[k]);
                }
            Colours(main.startColor, 0.5f, s.StartLo, s.StartHi, 0);
            var colours = ps.colorOverLifetime;
            if (colours.enabled)
                for (int k = 0; k < SmokeSource.Keys; k++)
                    Colours(colours.color, (float)k / (SmokeSource.Keys - 1), s.LifeLo, s.LifeHi, k * 4);
            var spin = ps.rotationOverLifetime;
            if (spin.enabled && !spin.separateAxes) Range(spin.z, out s.SpinMin, out s.SpinMax);
            if (renderer.renderMode != ParticleSystemRenderMode.Billboard) notes.Add($"{name}: drawn {renderer.renderMode} by the game, faced to the lens here");
            s.MostOfView = renderer.maxParticleSize > 0 ? renderer.maxParticleSize : double.PositiveInfinity;
            return s.Works ? s : null;
        }

        /* The colour the smoke's material is drawn in, and how the game's smoke control sets it by the air in flight. */
        private static void TintOf(ParticleSystem ps, Material material, SmokeSource s, string name, List<string> notes)
        {
            if (!material.HasProperty(TintColorId)) return;
            var tint = material.GetColor(TintColorId);
            s.Tint[0] = tint.r;
            s.Tint[1] = tint.g;
            s.Tint[2] = tint.b;
            s.Tint[3] = tint.a;
            var control = ps.GetComponent<SmokeTrailControl>();
            if (control == null) return;
            if (Shader.PropertyToID(control.shaderColorName) != TintColorId)
            {
                notes.Add($"{name}: its smoke control's {control.shaderColorName} is left out");
                return;
            }
            s.AirFade = true;
            s.FadeStartDns = control.fadeStartDns;
            s.FadeEndDns = control.fadeEndDns;
            s.MaxAlpha = control.maxAlpha;
            s.FadeToColour = control.fadeToColor;
            s.Faded[0] = control.fadedColor.r;
            s.Faded[1] = control.fadedColor.g;
            s.Faded[2] = control.fadedColor.b;
            s.Faded[3] = control.fadedColor.a;
        }

        private static DVec3 D(Vector3 v) => new DVec3(v.x, v.y, v.z);

        /* A curve's two bounds at `t`, the same for a curve that is not random. */
        private static void Bounds(ParticleSystem.MinMaxCurve c, float t, out double lo, out double hi)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.TwoConstants:
                    lo = c.constantMin;
                    hi = c.constantMax;
                    return;
                case ParticleSystemCurveMode.TwoCurves:
                    lo = c.curveMin != null ? c.curveMin.Evaluate(t) * c.curveMultiplier : c.curveMultiplier;
                    hi = c.curveMax != null ? c.curveMax.Evaluate(t) * c.curveMultiplier : c.curveMultiplier;
                    return;
                default:
                    lo = hi = Mean(c, t);
                    return;
            }
        }

        /* A colour's two bounds at `t`, RGBA into `lo` and `hi` at `at`. */
        private static void Colours(ParticleSystem.MinMaxGradient g, float t, float[] lo, float[] hi, int at)
        {
            Color a, b;
            switch (g.mode)
            {
                case ParticleSystemGradientMode.TwoColors:
                    a = g.colorMin;
                    b = g.colorMax;
                    break;
                case ParticleSystemGradientMode.TwoGradients:
                    a = g.gradientMin != null ? g.gradientMin.Evaluate(t) : g.color;
                    b = g.gradientMax != null ? g.gradientMax.Evaluate(t) : g.color;
                    break;
                default:
                    a = b = Mean(g, t);
                    break;
            }
            lo[at] = a.r; lo[at + 1] = a.g; lo[at + 2] = a.b; lo[at + 3] = a.a;
            hi[at] = b.r; hi[at + 1] = b.g; hi[at + 2] = b.b; hi[at + 3] = b.a;
        }

        /* For the log: a smoke effect's settings, and its thickest over life. */
        private static string Describe(SmokeSpec f)
        {
            var s = f.Source;
            int top = 0;
            for (int k = 1; k < SmokeSource.Keys; k++)
                if (s.LifeHi[k * 4 + 3] > s.LifeHi[top * 4 + 3]) top = k;
            string limit = double.IsInfinity(s.Limit) ? "none" : $"{s.Limit:F1}m/s@{s.Dampen:F2}";
            return $"smoke {s.Name}:{s.Input} rate={s.Rate:F0}/s life={s.LifeMin:F1}-{s.LifeMax:F1}s speed={0.5 * (s.SpeedMin + s.SpeedMax):F0} limit={limit} "
                + $"force=({s.ForceMin.X:F0}..{s.ForceMax.X:F0},{s.ForceMin.Y:F0}..{s.ForceMax.Y:F0},{s.ForceMin.Z:F0}..{s.ForceMax.Z:F0}) "
                + $"size={s.SizeMin:F1}-{s.SizeMax:F1}m x{s.SizeLo[0]:F2}->{s.SizeHi[SmokeSource.Keys - 1]:F2} alpha={s.LifeHi[top * 4 + 3]:F2}@{(double)top / (SmokeSource.Keys - 1):F2} "
                + $"scale={s.Scale:F2} at={(f.Transform ?? "fx")} material='{f.Material.name}' shader='{f.Material.shader.name}' mostAge={s.MostAgeS:F1}s";
        }

        private static void FromEffects(Part prefab, ModuleEnginesFX fx, List<PlumeSource> into, ref bool unknown)
        {
            foreach (var effect in prefab.GetComponents<EffectBehaviour>())
            {
                if (effect == null || string.IsNullOrEmpty(effect.effectName)) continue;
                PlumeInput input;
                if (effect.effectName == fx.powerEffectName) input = PlumeInput.Thrust;
                else if (effect.effectName == fx.runningEffectName || effect.effectName == fx.directThrottleEffectName) input = PlumeInput.Throttle;
                else continue;
                PlumeSource s = null;
                switch (effect)
                {
                    case ModelMultiParticleFX m:
                        s = FromModel(m.modelName, m.localPosition.z, m.emission, m.energy, m.speed);
                        break;
                    case ModelParticleFX m:
                        s = FromModel(m.modelName, m.localPosition.z, m.emission, m.energy, m.speed);
                        break;
                    case PrefabParticleFX p:
                        /* A one-shot burst is no part of a steady flame. */
                        if (p.oneShot) continue;
                        s = FromPrefab(p.prefabName, p.localOffset.z, p.emission, p.energy, p.speed);
                        break;
                    case PrefabMultiParticleFX p:
                        if (p.oneShot) continue;
                        s = FromPrefab(p.prefabName, p.localOffset.z, p.emission, p.energy, p.speed);
                        break;
                    default:
                        /* Sound and animation make no light; anything else is another mod's own way of drawing. */
                        string kind = effect.GetType().Name;
                        unknown |= !kind.StartsWith("Audio", StringComparison.Ordinal) && !kind.EndsWith("AnimationFX", StringComparison.Ordinal);
                        continue;
                }
                if (!Readable(s))
                {
                    unknown = true;
                    continue;
                }
                s.Input = input;
                into.Add(s);
            }
        }

        private static void FromGroups(Part prefab, ModuleEngines engine, List<PlumeSource> into, ref bool unknown)
        {
            bool any = false;
            if (prefab.fxGroups != null)
                foreach (var g in prefab.fxGroups)
                {
                    if (g == null || (g.name != "running" && g.name != "power")) continue;
                    any = true;
                    foreach (var ps in g.fxEmittersNewSystem)
                    {
                        var s = FromSystem(ps, ps != null ? ps.name : null, engine.fxOffset.z, null, null, null);
                        if (!Readable(s))
                        {
                            unknown = true;
                            continue;
                        }
                        s.Input = g.name == "running" ? PlumeInput.LegacyRunning : PlumeInput.LegacyPower;
                        into.Add(s);
                    }
                }
            unknown |= !any;
        }

        /* A flame whose particles this could not count is not taken for one that makes none. */
        private static bool Readable(PlumeSource s) => s != null && (!s.Lights || (s.RateMax > 0 && s.LifeMax > 0));

        private static PlumeSource FromModel(string name, double offset, FXCurve emission, FXCurve energy, FXCurve speed)
        {
            var model = string.IsNullOrEmpty(name) ? null : GameDatabase.Instance.GetModelPrefab(name);
            var e = model != null ? model.GetComponentInChildren<KSPParticleEmitter>(true) : null;
            if (e == null) return null;
            var s = new PlumeSource { Name = name, OffsetM = offset, Emission = Curve(emission), Energy = Curve(energy), Speed = Curve(speed) };
            float scale = MeanScale(e.transform.localScale);
            s.RateMin = e.minEmission;
            s.RateMax = e.maxEmission;
            s.LifeMin = e.minEnergy;
            s.LifeMax = e.maxEnergy;
            var axis = e.localVelocity.sqrMagnitude > 1e-6f ? e.localVelocity.normalized : e.force.sqrMagnitude > 1e-6f ? e.force.normalized : Vector3.forward;
            s.SpeedMps = e.localVelocity.magnitude * scale;
            s.ForceMps2 = Vector3.Dot(e.force, axis) * scale;
            /* Each particle gets a random velocity and force of up to these either way across the axis. */
            s.SideMps = 0.25 * (Mathf.Abs(e.rndVelocity.x) + Mathf.Abs(e.rndVelocity.y)) * scale;
            s.SideForceMps2 = 0.125 * (Mathf.Abs(e.rndForce.x) + Mathf.Abs(e.rndForce.y)) * scale;
            /* The emitter grows a particle along an ease from 1 to (1 + sizeGrow) to the power of its mean life (KSPParticleEmitter.SetupProperties). */
            double grown = Math.Pow(Math.Max(0, 1 + e.sizeGrow), 0.5 * (e.minEnergy + e.maxEnergy));
            double size = 0.5 * (e.minSize + e.maxSize) * scale;
            for (int k = 0; k < PlumeSource.Keys; k++)
            {
                double f = (double)k / (PlumeSource.Keys - 1);
                s.Size[k] = size * (1 + (grown - 1) * f * f * (3 - 2 * f));
            }
            var light = LightOf(e.material, out bool lit);
            Through(s, light);
            if (!lit) return s;
            /* Its colours over life are five keys evenly spaced, joined in straight lines (KSPParticleEmitter.SetupProperties). */
            var keys = e.doesAnimateColor && e.colorAnimation != null && e.colorAnimation.Length > 1 ? e.colorAnimation : null;
            for (int k = 0; k < PlumeSource.Keys; k++)
            {
                /* A colour that moves over life starts from the emitter's colour at full alpha (KSPParticleEmitter.EmitParticle). */
                var c = e.color;
                if (keys != null)
                {
                    float at = (float)k / (PlumeSource.Keys - 1) * (keys.Length - 1);
                    int i = Mathf.Min(keys.Length - 2, (int)at);
                    var a = Color.Lerp(keys[i], keys[i + 1], at - i);
                    c = new Color(c.r * a.r, c.g * a.g, c.b * a.b, a.a);
                }
                Put(s, k, c, light);
            }
            return s;
        }

        private static PlumeSource FromPrefab(string name, double offset, FXCurve emission, FXCurve energy, FXCurve speed)
        {
            var prefab = string.IsNullOrEmpty(name) ? null : Resources.Load("Effects/" + name) as GameObject;
            var ps = prefab != null ? prefab.GetComponentInChildren<ParticleSystem>(true) : null;
            return ps != null ? FromSystem(ps, name, offset, emission, energy, speed) : null;
        }

        private static PlumeSource FromSystem(ParticleSystem ps, string name, double offset, FXCurve emission, FXCurve energy, FXCurve speed)
        {
            if (ps == null) return null;
            var s = new PlumeSource { Name = name, OffsetM = offset, Emission = Curve(emission), Energy = Curve(energy), Speed = Curve(speed) };
            var main = ps.main;
            float scale = main.scalingMode == ParticleSystemScalingMode.Shape ? 1f
                : MeanScale(main.scalingMode == ParticleSystemScalingMode.Hierarchy ? ps.transform.lossyScale : ps.transform.localScale);
            Range(main.startLifetime, out s.LifeMin, out s.LifeMax);
            var rate = ps.emission.rateOverTime;
            Range(rate, out s.RateMin, out s.RateMax);
            Range(main.startSpeed, out double v0, out double v1);
            var drift = Vector3.zero;
            var vol = ps.velocityOverLifetime;
            if (vol.enabled) drift = new Vector3((float)Mean(vol.x, 0.5f), (float)Mean(vol.y, 0.5f), (float)Mean(vol.z, 0.5f));
            s.SpeedMps = (0.5 * (v0 + v1) + drift.magnitude) * scale;
            Spread(ps.shape, 0.5 * (v0 + v1) * scale, scale, s);
            var force = ps.forceOverLifetime;
            if (force.enabled && drift.sqrMagnitude > 1e-6f)
                s.ForceMps2 = Vector3.Dot(new Vector3((float)Mean(force.x, 0.5f), (float)Mean(force.y, 0.5f), (float)Mean(force.z, 0.5f)), drift.normalized) * scale;
            double size = Mean(main.startSize, 0.5f) * scale;
            var sizes = ps.sizeOverLifetime;
            for (int k = 0; k < PlumeSource.Keys; k++)
                s.Size[k] = size * (sizes.enabled ? Mean(sizes.size, (float)k / (PlumeSource.Keys - 1)) : 1);
            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            var light = LightOf(renderer != null ? renderer.sharedMaterial : null, out bool lit);
            Through(s, light);
            if (!lit) return s;
            var start = Mean(main.startColor, 0.5f);
            var colours = ps.colorOverLifetime;
            for (int k = 0; k < PlumeSource.Keys; k++)
            {
                float f = (float)k / (PlumeSource.Keys - 1);
                Put(s, k, colours.enabled ? start * Mean(colours.color, f) : start, light);
            }
            return s;
        }

        /*
         * How a cone or disc emitter spreads its particles across the axis:
         * they start anywhere over its mouth, and a cone tilts each outwards
         * in proportion to how far out it starts, by up to its angle. Other
         * shapes are taken to start on the axis.
         */
        private static void Spread(ParticleSystem.ShapeModule shape, double speed, double scale, PlumeSource s)
        {
            if (!shape.enabled) return;
            bool cone;
            switch (shape.shapeType)
            {
                case ParticleSystemShapeType.Cone:
                case ParticleSystemShapeType.ConeVolume:
                    cone = true;
                    break;
                case ParticleSystemShapeType.Circle:
                    cone = false;
                    break;
                default:
                    return;
            }
            var size = shape.scale;
            double radius = Math.Abs(shape.radius) * 0.5 * (Mathf.Abs(size.x) + Mathf.Abs(size.y)) * scale;
            double outwards = PlumeSource.MeanOut(Math.Max(0, Math.Min(1, shape.radiusThickness)));
            s.SideM = radius * outwards;
            if (cone) s.SideMps += Math.Abs(speed) * Math.Sin(Math.Max(0, Math.Min(90, shape.angle)) * Math.PI / 180) * outwards;
        }

        private static void Through(PlumeSource s, Color light)
        {
            s.MaterialR = light.r;
            s.MaterialG = light.g;
            s.MaterialB = light.b;
        }

        /* One particle's light at life key `k`: its colour times its alpha, through the material. */
        private static void Put(PlumeSource s, int k, Color c, Color light)
        {
            float a = Mathf.Max(0, c.a);
            s.R[k] = Math.Max(0, c.r) * a * light.r;
            s.G[k] = Math.Max(0, c.g) * a * light.g;
            s.B[k] = Math.Max(0, c.b) * a * light.b;
        }

        /*
         * What a material adds for a white particle of full alpha, averaged
         * over its square. The game's additive particle shaders draw twice
         * vertex colour times tint times texture, its alpha scaling what is
         * added, so a tint counts four times its colour times its alpha. A
         * material that is not additive is smoke, which adds no light.
         */
        private static Color LightOf(Material material, out bool lit)
        {
            lit = false;
            if (material == null || material.shader == null) return Color.black;
            string shader = material.shader.name;
            if (shader.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) < 0) return Color.black;
            lit = true;
            var light = TextureLight(material.mainTexture);
            if (material.HasProperty(TintColorId))
            {
                var tint = material.GetColor(TintColorId);
                float k = 4 * Mathf.Max(0, tint.a);
                light = new Color(light.r * tint.r * k, light.g * tint.g * k, light.b * tint.b * k, 1);
            }
            return light;
        }

        /* A texture's colour times its alpha, averaged: read once from a small copy made on the GPU, since particle textures are not readable. */
        private static Color TextureLight(Texture texture)
        {
            if (texture == null) return Color.white;
            if (s_textures.TryGetValue(texture, out var known)) return known;
            var light = Color.white;
            var was = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(TextureSample, TextureSample, 0, RenderTextureFormat.ARGB32);
            Texture2D read = null;
            try
            {
                Graphics.Blit(texture, rt);
                RenderTexture.active = rt;
                read = new Texture2D(TextureSample, TextureSample, TextureFormat.RGBA32, false);
                read.ReadPixels(new Rect(0, 0, TextureSample, TextureSample), 0, 0, false);
                double r = 0, g = 0, b = 0;
                var pixels = read.GetPixels();
                foreach (var p in pixels)
                {
                    r += p.r * p.a;
                    g += p.g * p.a;
                    b += p.b * p.a;
                }
                int n = Math.Max(1, pixels.Length);
                light = new Color((float)(r / n), (float)(g / n), (float)(b / n), 1);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} event=past-plumes texture '{texture.name}' could not be read, taken as white: {ex.Message}");
            }
            finally
            {
                RenderTexture.active = was;
                RenderTexture.ReleaseTemporary(rt);
                if (read != null) UnityEngine.Object.Destroy(read);
            }
            return s_textures[texture] = light;
        }

        private static PlumeCurve Curve(FXCurve c)
        {
            if (c == null) return PlumeCurve.One;
            if (c.evalSingle || c.keyFrames == null || c.keyFrames.Count == 0) return new PlumeCurve(c.singleValue);
            var t = new double[c.keyFrames.Count];
            var v = new double[c.keyFrames.Count];
            for (int i = 0; i < t.Length; i++)
            {
                t[i] = c.keyFrames[i].time;
                v[i] = c.keyFrames[i].value;
            }
            return new PlumeCurve(t, v);
        }

        private static float MeanScale(Vector3 s)
        {
            float m = (Mathf.Abs(s.x) + Mathf.Abs(s.y) + Mathf.Abs(s.z)) / 3f;
            return m > 0 && !float.IsInfinity(m) ? m : 1f;
        }

        private static void Range(ParticleSystem.MinMaxCurve c, out double min, out double max)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.Constant:
                    min = max = c.constant;
                    return;
                case ParticleSystemCurveMode.TwoConstants:
                    min = c.constantMin;
                    max = c.constantMax;
                    return;
                default:
                    min = max = Mean(c, 0.5f);
                    return;
            }
        }

        private static double Mean(ParticleSystem.MinMaxCurve c, float t)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.Constant: return c.constant;
                case ParticleSystemCurveMode.TwoConstants: return 0.5 * (c.constantMin + c.constantMax);
                case ParticleSystemCurveMode.Curve: return c.curve != null ? c.curve.Evaluate(t) * c.curveMultiplier : c.curveMultiplier;
                case ParticleSystemCurveMode.TwoCurves:
                    return c.curveMin != null && c.curveMax != null ? 0.5 * (c.curveMin.Evaluate(t) + c.curveMax.Evaluate(t)) * c.curveMultiplier : c.curveMultiplier;
                default: return c.constant;
            }
        }

        private static Color Mean(ParticleSystem.MinMaxGradient g, float t)
        {
            switch (g.mode)
            {
                case ParticleSystemGradientMode.Color: return g.color;
                case ParticleSystemGradientMode.TwoColors: return Color.Lerp(g.colorMin, g.colorMax, 0.5f);
                case ParticleSystemGradientMode.Gradient:
                case ParticleSystemGradientMode.RandomColor:
                    return g.gradient != null ? g.gradient.Evaluate(t) : g.color;
                case ParticleSystemGradientMode.TwoGradients:
                    return g.gradientMin != null && g.gradientMax != null ? Color.Lerp(g.gradientMin.Evaluate(t), g.gradientMax.Evaluate(t), 0.5f) : g.color;
                default: return g.color;
            }
        }

        /* For the log: each source's settings, what its material adds, and a particle's light at birth and at its brightest. */
        private static string Describe(List<PlumeSource> sources)
        {
            var parts = new List<string>();
            foreach (var s in sources)
            {
                int top = 0;
                for (int k = 1; k < PlumeSource.Keys; k++)
                    if (s.R[k] + s.G[k] + s.B[k] > s.R[top] + s.G[top] + s.B[top]) top = k;
                parts.Add($"{s.Name}:{s.Input} rate={0.5 * (s.RateMin + s.RateMax):F0}/s life={0.5 * (s.LifeMin + s.LifeMax):F2}s speed={s.SpeedMps:F1} force={s.ForceMps2:F1} "
                    + $"offset={s.OffsetM:F2}m side={s.SideM:F2}m+{s.SideMps:F1}m/s size={s.Size[0]:F2}->{s.Size[PlumeSource.Keys - 1]:F2}m material=({s.MaterialR:F3},{s.MaterialG:F3},{s.MaterialB:F3}) "
                    + $"light0=({s.R[0]:F3},{s.G[0]:F3},{s.B[0]:F3}) peak=({s.R[top]:F3},{s.G[top]:F3},{s.B[top]:F3})@{(double)top / (PlumeSource.Keys - 1):F2} lit={s.Lights}");
            }
            return string.Join("; ", parts);
        }
    }

    /* One smoke effect of an engine type, and where its emitter sits on the part. */
    internal sealed class SmokeSpec
    {
        public SmokeSource Source;
        public Material Material;
        /*
         * Null for an emitter of the part's own fx lines, at PartAt turned
         * PartTurn on the part; otherwise the model transform it hangs
         * from, the first of that name or, with Every, each, at PartAt
         * turned PartTurn on it.
         */
        public string Transform;
        public bool Every;
        public Vector3 PartAt;
        public Quaternion PartTurn = Quaternion.identity;
    }
}
