using System;
using System.Collections.Generic;
using System.Linq;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

PlumeFamily Family(string type, params string[] propellants) => PlumeShape.FamilyOf(type, propellants);
PlumeShape At(PlumeNozzle nozzle, double throttle, double atm)
{
    if (!nozzle.TryAt(throttle, atm, out var shape)) throw new Exception("no plume");
    return shape;
}

/* Which engines burn with what. */
Check(Family("LiquidFuel", "LiquidFuel", "Oxidizer") == PlumeFamily.Liquid, "liquid fuel and oxidizer");
Check(Family("SolidBooster", "SolidFuel") == PlumeFamily.Solid, "solid fuel");
Check(Family("Generic", "SolidFuel") == PlumeFamily.Solid, "solid fuel, whatever the engine calls itself");
Check(Family("MonoProp", "MonoPropellant") == PlumeFamily.Mono, "monopropellant");
Check(Family("Electric", "ElectricCharge", "XenonGas") == PlumeFamily.Ion, "xenon");
Check(Family("Nuclear", "LiquidFuel") == PlumeFamily.Nuclear, "nuclear");
Check(Family("Turbine", "LiquidFuel", "IntakeAir") == PlumeFamily.Jet, "a jet");
Check(Family("Generic", "LiquidFuel", "IntakeAtm") == PlumeFamily.Jet, "a jet by its air");
Check(Family("LiquidFuel", "LqdHydrogen", "Oxidizer") == PlumeFamily.Hydrogen, "hydrogen");
Check(Family("Generic", "Aerozine50", "NTO") == PlumeFamily.Liquid, "unknown propellants burn as liquid fuel");
Check(Family("Piston", "LiquidFuel", "IntakeAir") == PlumeFamily.None, "a propeller has none");
Check(Family("Turbine", "ElectricCharge", "IntakeAir") == PlumeFamily.None, "an electric fan has none");
Check(Family("Electric", "ElectricCharge") == PlumeFamily.None && Family("Generic") == PlumeFamily.None && PlumeShape.FamilyOf(null, null) == PlumeFamily.None,
    "nothing thrown out, nothing to see");
Check(PlumeShape.FamilyOf("LiquidFuel", new string[] { null, "LiquidFuel" }) == PlumeFamily.Liquid, "an unnamed propellant is passed over");

/* A nozzle's size, from how much thrust the air takes off it. */
var swivel = PlumeNozzle.Of(PlumeFamily.Liquid, 215, 1, 320, 250);
var terrier = PlumeNozzle.Of(PlumeFamily.Liquid, 60, 1, 345, 85);
var mainsail = PlumeNozzle.Of(PlumeFamily.Liquid, 1500, 1, 310, 285);
var hammer = PlumeNozzle.Of(PlumeFamily.Solid, 227, 1, 195, 170);
var dawn = PlumeNozzle.Of(PlumeFamily.Ion, 2, 1, 4200, 100);
var juno = PlumeNozzle.Of(PlumeFamily.Jet, 20, 1, 6400, 6400);
Check(swivel.RadiusM > 0.35 && swivel.RadiusM < 0.6, $"a 1.25 m engine's nozzle fits under it ({swivel.RadiusM:F2} m)");
Check(mainsail.RadiusM > swivel.RadiusM && mainsail.RadiusM < 1.25, $"a 2.5 m engine's is bigger and fits too ({mainsail.RadiusM:F2} m)");
Check(terrier.RadiusM > 0.3 && terrier.RadiusM < 0.6, $"a vacuum engine's is wide for its thrust ({terrier.RadiusM:F2} m)");
Check(dawn.RadiusM > 0.03 && dawn.RadiusM < 0.3, $"an ion engine's is small ({dawn.RadiusM:F2} m)");
Check(juno.RadiusM > 0.1 && juno.RadiusM < 0.35, $"a small jet's ({juno.RadiusM:F2} m)");
var quarter = PlumeNozzle.Of(PlumeFamily.Liquid, 1500, 0.25, 310, 285);
Check(Math.Abs(quarter.RadiusM * 2 - mainsail.RadiusM) < 1e-6, "four nozzles share one engine's area");
foreach (var (vac, sea) in new[] { (300.0, 300.0), (300.0, 400.0), (300.0, 0.0), (300.0, -50.0), (0.0, 0.0), (double.NaN, 100.0), (300.0, double.NaN) })
{
    var odd = PlumeNozzle.Of(PlumeFamily.Liquid, 500, 1, vac, sea);
    Check(odd.RadiusM > 0.1 && odd.RadiusM < 2, $"an odd efficiency curve ({vac}, {sea}) still gives a sensible nozzle ({odd.RadiusM:F2} m)");
}
foreach (double thrust in new[] { 0, -5, double.NaN, double.PositiveInfinity })
    Check(!PlumeNozzle.Of(PlumeFamily.Liquid, thrust, 1, 300, 250).Works, $"a thrust of {thrust} has no plume");
Check(!PlumeNozzle.Of(PlumeFamily.Liquid, 100, 0, 300, 250).Works, "a nozzle with no share of the thrust has no plume");
Check(!PlumeNozzle.Of(PlumeFamily.None, 100, 1, 300, 250).Works, "an engine of no family has no plume");

/* Off. */
Check(!swivel.TryAt(0, 1, out _), "no throttle, no plume");
Check(!swivel.TryAt(PlumeShape.OffBelow * 0.99, 1, out _), "what the record rounds to off is off");
Check(!swivel.TryAt(-1, 1, out _) && !swivel.TryAt(double.NaN, 1, out _), "a throttle that makes no sense is off");
Check(!default(PlumeNozzle).TryAt(1, 1, out _), "no nozzle, no plume");
Check(swivel.TryAt(1, double.NaN, out var unknown) && unknown.LengthM == At(swivel, 1, 0).LengthM, "air that cannot be read is none");

/* Throttle: longer and brighter as it opens, and it starts from nothing. */
double[] throttles = { 0.02, 0.05, 0.1, 0.3, 0.6, 1 };
foreach (double atm in new[] { 0.0, 0.3, 1.0 })
{
    var shapes = throttles.Select(t => At(swivel, t, atm)).ToArray();
    Check(shapes.Zip(shapes.Skip(1), (a, b) => b.LengthM > a.LengthM && b.GlowAt(0.2) > a.GlowAt(0.2)).All(x => x), $"more throttle is longer and brighter at {atm} atm");
}
Check(At(swivel, 0.011, 1).GlowAt(0) < 0.1 * At(swivel, 1, 1).GlowAt(0), "it lights and dies away without a jump");
Check(At(swivel, 5, 1).LengthM == At(swivel, 1, 1).LengthM, "throttle past full is full");

/* Air: narrow, short and bright under pressure, wide, long and faint without. */
double[] air = { 0, 0.001, 0.01, 0.1, 0.5, 1, 5 };
foreach (var (name, nozzle) in new[] { ("liquid", swivel), ("solid", hammer), ("monopropellant", PlumeNozzle.Of(PlumeFamily.Mono, 20, 1, 250, 120)) })
{
    var shapes = air.Select(p => At(nozzle, 1, p)).ToArray();
    bool falls = true;
    for (int i = 1; i < shapes.Length; i++)
        falls &= shapes[i].LengthM < shapes[i - 1].LengthM && shapes[i].RadiusAt(0.5) < shapes[i - 1].RadiusAt(0.5) && shapes[i].GlowAt(0.5) > shapes[i - 1].GlowAt(0.5);
    Check(falls, $"{name}: thicker air is shorter, narrower and brighter all the way");
}
var sea1 = At(swivel, 1, 1);
var space = At(swivel, 1, 0);
Check(sea1.LengthM > 5 && sea1.LengthM < 15, $"at sea level it is a few metres long ({sea1.LengthM:F1} m)");
Check(space.LengthM > 2 * sea1.LengthM && space.LengthM < 60, $"in space it is much longer ({space.LengthM:F1} m)");
Check(space.RadiusAt(1) > 3 * swivel.RadiusM && sea1.RadiusAt(1) < swivel.RadiusM, "it spreads in space and tapers at sea level");
Check(At(juno, 1, 1).LengthM < 0.5 * At(PlumeNozzle.Of(PlumeFamily.Liquid, 20, 1, 300, 250), 1, 1).LengthM + 1 && At(juno, 1, 1).GlowAt(0) < 0.5 * sea1.GlowAt(0), "a jet's is short and faint");

/* Every family, everywhere: bright at the nozzle, gone at the end, and finite. */
foreach (PlumeFamily f in Enum.GetValues(typeof(PlumeFamily)))
{
    if (f == PlumeFamily.None) continue;
    bool fades = true, sane = true, still = true;
    foreach (double p in air)
        foreach (double t in throttles)
        {
            var s = At(PlumeNozzle.Of(f, 100, 1, 300, 250), t, p);
            for (int i = 1; i <= 20; i++) fades &= s.GlowAt(i / 20.0) < s.GlowAt((i - 1) / 20.0);
            fades &= s.GlowAt(1) == 0;
            for (int i = 0; i < PlumeShape.Puffs; i++)
            {
                var puff = s.PuffAt(i);
                foreach (double v in new double[] { puff.Along, puff.HalfLength, puff.Radius, puff.R, puff.G, puff.B })
                    sane &= !double.IsNaN(v) && !double.IsInfinity(v) && v >= 0;
                sane &= puff.HalfLength > 0 && puff.Radius > 0 && puff.Along <= s.LengthM && puff.R <= 1.5f && puff.G <= 1.5f && puff.B <= 1.5f;
                var again = s.PuffAt(i);
                still &= again.Equals(puff);
            }
        }
    Check(fades, $"{f}: brightest at the nozzle, fading to nothing");
    Check(sane, $"{f}: every puff is finite, lit and inside the plume");
    Check(still, $"{f}: one setting always looks the same");
}

/* The puffs together make the glow asked for, and hold up from any side. */
double Side(PlumeShape s, double u, double sin)
{
    double sum = 0;
    for (int i = 0; i < PlumeShape.Puffs; i++)
    {
        var puff = s.PuffAt(i);
        PlumeShape.Seen(puff, sin, s.EndOn, out double half, out double gain);
        double x = (u * s.LengthM - puff.Along) * sin / half;
        if (Math.Abs(x) < 1) sum += puff.R * gain * (1 - x * x) * (1 - x * x);
    }
    return sum;
}
foreach (var (name, s) in new[] { ("sea level", sea1), ("space", space) })
{
    bool close = true;
    for (double u = 0.05; u <= 0.8; u += 0.01)
    {
        double want = s.GlowAt(u) * s.RedAt(u), got = Side(s, u, 1);
        close &= got > 0.6 * want && got < 1.5 * want;
    }
    Check(close, $"{name}: seen from the side it is one smooth flame, not a row of puffs");
    double end = 0;
    for (int i = 0; i < PlumeShape.Puffs; i++)
    {
        var puff = s.PuffAt(i);
        PlumeShape.Seen(puff, 0, s.EndOn, out double half, out double gain);
        close &= Math.Abs(half - puff.Radius) < 1e-9;
        end += puff.R * gain;
    }
    Check(close && end > 0.15 && end < 6, $"{name}: looked at along its length it is round and still lit ({end:F2})");
}
Check(PlumeShape.NearFade(0, 1) == 0 && PlumeShape.NearFade(10, 1) == 1 && PlumeShape.NearFade(1, 1) > 0 && PlumeShape.NearFade(1, 1) < 1,
    "a puff the lens is inside does not white the picture out");

/* ---- A flame drawn from the game's own particle effects ---- */

/* FX curves: flat tangents between keys, held past the ends, in any key order. */
var ramp = new PlumeCurve(new double[] { 1, 0, 0.5 }, new double[] { 1, 0, 0.25 });
Check(new PlumeCurve(0.7).At(-3) == 0.7 && new PlumeCurve(0.7).At(9) == 0.7, "a single value is the same everywhere");
Check(ramp.At(-1) == 0 && ramp.At(0) == 0 && ramp.At(0.5) == 0.25 && ramp.At(2) == 1, "keys are met exactly and held past the ends");
Check(Math.Abs(ramp.At(0.25) - 0.125) < 1e-12 && ramp.At(0.05) < 0.25 * 0.1, "between keys the curve eases out of one and into the next");
Check(new PlumeCurve(new double[0], new double[0]).At(0.3) == 1, "no keys is a curve of 1, as the game's default");

/*
 * Sources as the game's own models set them up (Squad/FX/*.mu, read from the
 * files), through a material taken to add a quarter of a white particle's
 * light. Twin-Boar: ks1_Exhaust under emission 0 to 5% and 1.25 at full.
 */
PlumeSource Ksp(string name, PlumeInput input, double size, double grow, double life0, double life1, double rate0, double rate1, double speed, double force,
    double side, double sideForce, double[][] colours, PlumeCurve emission = null)
{
    var s = new PlumeSource { Name = name, Input = input, RateMin = rate0, RateMax = rate1, LifeMin = life0, LifeMax = life1, SpeedMps = speed, ForceMps2 = force,
        SideMps = side, SideForceMps2 = sideForce, Emission = emission ?? PlumeCurve.One };
    double grown = Math.Pow(1 + grow, 0.5 * (life0 + life1));
    for (int k = 0; k < PlumeSource.Keys; k++)
    {
        double f = (double)k / (PlumeSource.Keys - 1);
        s.Size[k] = size * (1 + (grown - 1) * f * f * (3 - 2 * f));
        /* The model's five colour keys, evenly spaced and joined in straight lines. */
        double at = f * (colours.Length - 1);
        int i = Math.Min(colours.Length - 2, (int)at);
        double w = at - i;
        double C(int c) => colours[i][c] + (colours[i + 1][c] - colours[i][c]) * w;
        s.R[k] = C(0) * C(3) * 0.25;
        s.G[k] = C(1) * C(3) * 0.25;
        s.B[k] = C(2) * C(3) * 0.25;
    }
    return s;
}

/*
 * A source as a Unity particle system sets it up, from its keyed curves:
 * size over life as (time, value) pairs joined in straight lines, colour
 * keys (time, r, g, b) and alpha keys (time, a) as a gradient joins them,
 * through a material that adds `light` of a white particle of full alpha.
 */
double Keyed(double[][] keys, int c, double f)
{
    if (f <= keys[0][0]) return keys[0][c];
    for (int i = 0; i < keys.Length - 1; i++)
        if (f <= keys[i + 1][0]) return keys[i][c] + (keys[i + 1][c] - keys[i][c]) * (f - keys[i][0]) / (keys[i + 1][0] - keys[i][0]);
    return keys[keys.Length - 1][c];
}
PlumeSource Shuriken(string name, double rate, double life, double speed, double size, double[][] sizes, double[][] colours, double[][] alphas, double light)
{
    var s = new PlumeSource { Name = name, Input = PlumeInput.LegacyRunning, RateMin = rate, RateMax = rate, LifeMin = life, LifeMax = life, SpeedMps = speed,
        MaterialR = light, MaterialG = light, MaterialB = light };
    for (int k = 0; k < PlumeSource.Keys; k++)
    {
        double f = (double)k / (PlumeSource.Keys - 1), a = Keyed(alphas, 1, f) * light;
        s.Size[k] = size * Keyed(sizes, 1, f);
        s.R[k] = Keyed(colours, 1, f) * a;
        s.G[k] = Keyed(colours, 2, f) * a;
        s.B[k] = Keyed(colours, 3, f) * a;
    }
    return s;
}
var boarCurve = new PlumeCurve(new double[] { 0, 0.05, 0.075, 1 }, new double[] { 0, 0, 0.25, 1.25 });
var ks1 = Ksp("ks1_Exhaust", PlumeInput.Throttle, 2.5, -0.95, 0.5, 0.6, 150, 170, 20, 0, 0.16, 0.15,
    new[] { new[] { 0.249, 0.35, 0.434, 1 }, new[] { 0.381, 0.714, 0.824, 0.733 }, new[] { 0.826, 0.706, 1, 0.537 }, new[] { 0.227, 0, 0.397, 0.412 }, new[] { 0.093, 0.005, 0.118, 0.161 } },
    boarCurve);
/* Its model sits a little inside the nozzle. */
ks1.OffsetM = -0.08;
var ion = Ksp("IonPlume", PlumeInput.Thrust, 0.35, 10000, 0.15, 0.2, 350, 350, 0, 100, 0, 5.5,
    new[] { new[] { 0.255, 0.994, 1, 0.024 }, new[] { 0.216, 0.836, 1, 0.024 }, new[] { 0.176, 0.663, 1, 0.02 }, new[] { 0.137, 0.474, 1, 0.016 }, new[] { 0.098, 0.269, 1, 0.012 } },
    new PlumeCurve(new double[] { 0, 0.25, 1 }, new double[] { 0, 0.5, 1 }));
/*
 * A part's own blue flame under ModuleEngines' running group, as the game's
 * Effects/fx_exhaustFlame_blue prefab sets it up (read from resources.assets):
 * born unseen, it lights within the first 4% of its life. Its material, a
 * tint of 0.537 at alpha 0.392 over a texture taken to average 0.3, adds
 * 0.25 of a white particle's light. It starts 0.574 m past the thrust
 * transform, where the Swivel's fxOffset puts it.
 */
var blue = Shuriken("fx_exhaustFlame_blue", 98.23, 0.25, 20, 1.5,
    new[] { new[] { 0, 1.0 }, new[] { 1, 0.0224 } },
    new[] { new[] { 0, 0.753, 0.816, 1 }, new[] { 0.25, 0.553, 0.682, 1 }, new[] { 0.5, 0.518, 0.663, 1 }, new[] { 0.75, 0.494, 0.643, 1 }, new[] { 1, 0.322, 0.498, 0.941 } },
    new[] { new[] { 0.0159, 0 }, new[] { 0.0375, 0.431 }, new[] { 0.5, 0.404 }, new[] { 0.75, 0.337 }, new[] { 1, 0.039 } }, 0.25);
blue.OffsetM = 0.574;
/*
 * A Flea's yellow flame, from Effects/fx_exhaustFlame_yellow: thousands of
 * particles a second thrown out of a cone 1.42 m across that opens 5 degrees
 * either way, so it billows out as it goes.
 */
var yellow = Shuriken("fx_exhaustFlame_yellow", 4000, 0.18, 120, 2.1 * 1.5,
    new[] { new[] { 0, 0.3 }, new[] { 1, 0.6 } },
    new[] { new double[] { 0, 1, 1, 1 }, new[] { 0.353, 1, 0.96, 0.45 }, new[] { 0.6, 1, 0.48, 0 }, new[] { 0.8, 0.44, 0.12, 0.12 }, new[] { 1, 1, 0.33, 0 } },
    new[] { new[] { 0, 0.378 }, new[] { 0.35, 0.378 }, new[] { 0.6, 0.172 }, new[] { 0.8, 0.092 }, new[] { 0.9, 0.015 }, new[] { 0.95, 0 } }, 0.2);
var yellowColumn = Shuriken("column", 4000, 0.18, 120, 2.1 * 1.5,
    new[] { new[] { 0, 0.3 }, new[] { 1, 0.6 } },
    new[] { new double[] { 0, 1, 1, 1 }, new double[] { 1, 1, 1, 1 } },
    new[] { new[] { 0, 0.378 }, new[] { 1.0, 0.378 } }, 0.2);
yellow.SideM = 0.71 * PlumeSource.MeanOut(1);
yellow.SideMps = 120 * Math.Sin(5 * Math.PI / 180) * PlumeSource.MeanOut(1);
var smoke = new PlumeSource { Name = "fx_smokeTrail_light", Input = PlumeInput.Thrust, RateMin = 50, RateMax = 50, LifeMin = 3, LifeMax = 3, SpeedMps = 5 };
for (int k = 0; k < PlumeSource.Keys; k++) smoke.Size[k] = 1;

var boar = new PlumeLook(new[] { ks1, smoke });
var dawnLook = new PlumeLook(new[] { ion });
var swivelLook = new PlumeLook(new[] { blue });
var wheesley = new PlumeLook(new[] { smoke });
Check(!wheesley.Draws && wheesley.At(1, 1) == null, "an engine the game draws with smoke alone, as a jet, has no flame");
Check(boar.Draws && boar.Sources == 1, "smoke beside a flame is left out");
Check(new PlumeLook(null).At(1, 1) == null && new PlumeLook(new PlumeSource[] { null }).At(1, 1) == null, "no effects, no flame");

double Sum(PlumeLit lit, Func<PlumePuff, double> of) => lit == null ? 0 : Enumerable.Range(0, PlumeShape.Puffs).Sum(i => of(lit.PuffAt(i)));
double Light(PlumeLit lit) => Sum(lit, p => (p.R + p.G + p.B) * p.Radius * p.Spacing);
double Peak(PlumeLit lit) => lit == null ? 0 : Enumerable.Range(0, PlumeShape.Puffs).Max(i => { var p = lit.PuffAt(i); return Math.Max(p.R, Math.Max(p.G, p.B)); });

/* Colour: each flame its own, from its particles. */
var boarFull = boar.At(1, 1);
var dawnFull = dawnLook.At(1, 1);
var swivelSea = swivelLook.At(1, 0.78);
Check(Sum(dawnFull, p => p.B) > 1.5 * Sum(dawnFull, p => p.G) && Sum(dawnFull, p => p.G) > 2 * Sum(dawnFull, p => p.R), "an ion engine's is blue");
Check(Sum(swivelSea, p => p.B) > Sum(swivelSea, p => p.G) && Sum(swivelSea, p => p.G) > Sum(swivelSea, p => p.R), "a part's own blue flame is blue-white, not orange");

/* Bright at the nozzle: the young particles that overlap the place the flame starts light it, though each is born unseen. */
double NearLight(PlumeLit lit, double from, double to) => Enumerable.Range(0, PlumeShape.Puffs).Select(i => lit.PuffAt(i)).Where(p => p.Along >= from && p.Along <= to).Select(p => (double)p.B).DefaultIfEmpty(0).Max();
foreach (var (name, thrust) in new[] { ("full", 0.78), ("half", 0.39), ("a tenth", 0.078) })
{
    var flame = swivelLook.At(thrust / 0.78, thrust);
    double nozzle = NearLight(flame, 0, 0.574 + 0.5), brightest = Peak(flame);
    Check(nozzle > 0.5 * brightest, $"at {name} throttle a flame born unseen is still bright where it leaves the nozzle ({nozzle:F2} of {brightest:F2})");
}
Check(Peak(swivelLook.At(1, 0.78)) > Peak(swivelLook.At(0.1, 0.078)) && swivelLook.At(1, 0.78).LengthM > swivelLook.At(0.1, 0.078).LengthM,
    "and bigger and brighter with more throttle");

/* Seen end on, a flame of particles keeps all its light, as the game's facing squares stack up; a plain one keeps a fifth. */
var swivelShape = new PlumeShape(swivelSea);
double EndOnLight(PlumeShape shape) => Enumerable.Range(0, PlumeShape.Puffs).Sum(i =>
{
    var p = shape.PuffAt(i);
    PlumeShape.Seen(p, 0, shape.EndOn, out double h, out double g);
    return (p.R + p.G + p.B) * g * h * p.Radius;
});
double SideLight(PlumeShape shape) => Enumerable.Range(0, PlumeShape.Puffs).Sum(i =>
{
    var p = shape.PuffAt(i);
    PlumeShape.Seen(p, 1, shape.EndOn, out double h, out double g);
    return (p.R + p.G + p.B) * g * h * p.Radius;
});
Check(Math.Abs(EndOnLight(swivelShape) / SideLight(swivelShape) - 1) < 1e-9, "a flame of particles adds the same light end on as from the side");
Check(Math.Abs(EndOnLight(sea1) / SideLight(sea1) - 0.2) < 0.05, "a plain one a fifth of it");

/* Width: a cone that opens throws its particles out, so the flame billows; one that does not stays a column. */
var flea = new PlumeLook(new[] { yellow }).At(1, 0.85);
var column = new PlumeLook(new[] { yellowColumn }).At(1, 0.85);
double Widest(PlumeLit lit) => Enumerable.Range(0, PlumeShape.Puffs).Max(i => lit.PuffAt(i).Radius);
Check(Widest(flea) > 1.5 * Widest(column), $"a Flea's flame billows out of its wide cone ({Widest(flea):F2} m against {Widest(column):F2} m)");
Check(flea.PuffAt(PlumeShape.Puffs / 2).Radius > flea.PuffAt(1).Radius, "and widens as it goes");
Check(PlumeSource.MeanOut(0) == 1 && Math.Abs(PlumeSource.MeanOut(1) - 2.0 / 3) < 1e-12 && PlumeSource.MeanOut(0.5) < 1 && PlumeSource.MeanOut(0.5) > 2.0 / 3,
    "particles spread over a disc lie two thirds of the way out on average, and on its rim when they start there");

/* Brightness: of the size the game's particles give, so a big flame is bright and the ion's soft glow is faint. */
Check(Peak(swivelSea) > 1 && Peak(swivelSea) < 8, $"a 1.25 m engine's flame is bright enough to burn white at its core ({Peak(swivelSea):F2})");
Check(Peak(boarFull) > 1, $"so is a Twin-Boar's ({Peak(boarFull):F2})");
Check(Peak(dawnFull) > 0.02 && Peak(dawnFull) < Peak(swivelSea), $"an ion engine's is dimmer ({Peak(dawnFull):F2})");

/* Size: as far as the particles fly, as wide as they grow. */
Check(Math.Abs(boarFull.LengthM - (-0.08 + 20 * 0.55 + 0.5 * 2.5 * Math.Pow(0.05, 0.55))) < 1e-9, $"a flame reaches as far as its particles fly in their life ({boarFull.LengthM:F2} m)");
Check(Math.Abs(dawnFull.LengthM - (0.5 * 100 * 0.175 * 0.175 + 0.5 * 0.35 * Math.Pow(10001, 0.175))) < 1e-9, $"pushed by a force from rest, too ({dawnFull.LengthM:F2} m)");
Check(boarFull.PuffAt(0).Radius > boarFull.PuffAt(PlumeShape.Puffs - 1).Radius, "a shrinking particle's flame narrows to its end");
Check(dawnFull.PuffAt(PlumeShape.Puffs - 1).Radius > dawnFull.PuffAt(0).Radius, "a growing one's widens");

/* Throttle and thrust, as the game feeds each effect. */
Check(boar.At(0.04, 0.04) == null && boar.At(0.1, 0.1) != null, "an effect the game emits nothing from at low throttle shows nothing there");
Check(Light(boar.At(0.5, 0.5)) < Light(boarFull) && Light(boar.At(0.1, 0.1)) < Light(boar.At(0.5, 0.5)), "more throttle, more light");
Check(dawnLook.At(1, 0) == null && dawnLook.At(1, 0.5) != null, "an effect fed thrust is out when the engine gives none");
var swivelSpace = swivelLook.At(1, 1);
double Reach(PlumeLit lit) => lit.LengthM - blue.OffsetM;
Check(swivelSpace.LengthM > swivelSea.LengthM && Math.Abs(Reach(swivelSpace) / Reach(swivelSea) - 1.75 / 1.56) < 0.02,
    "a part's own flame grows with thrust, as the game grows it, so it is longer in vacuum than at sea level");
Check(Math.Abs(Reach(swivelLook.At(0.05, 0.05)) / Reach(swivelSpace) - 0.5 / 1.75) < 0.02, "and is never smaller than half its size");
Check(swivelLook.At(1, 0) == null, "and is out without thrust");
var legacyPower = Ksp("fx_power", PlumeInput.LegacyPower, 1, 0, 0.5, 0.5, 50, 50, 10, 0, 0, 0,
    Enumerable.Repeat(new[] { 1.0, 1, 1, 1 }, 5).ToArray());
var powered = new PlumeLook(new[] { legacyPower });
Check(powered.At(0, 0) == null && Math.Abs(powered.At(1, 0).LengthM / powered.At(0.01, 0).LengthM - 1.2 / (0.45 + 0.75 * 0.015625)) < 0.02,
    "a part's own power effect follows the throttle from 0.45 to 1.2 of its size");

/* Light is kept: the flame adds what its particles add, however they are spread. */
double ParticleLight(PlumeSource s, double rate, double life)
{
    double sum = 0; int n = 4000;
    for (int k = 0; k < n; k++)
    {
        double f = (k + 0.5) / n, at = f * (PlumeSource.Keys - 1);
        int i = Math.Min(PlumeSource.Keys - 2, (int)at);
        double w = at - i;
        double size = s.Size[i] + (s.Size[i + 1] - s.Size[i]) * w;
        sum += (s.R[i] + (s.R[i + 1] - s.R[i]) * w + s.G[i] + (s.G[i + 1] - s.G[i]) * w + s.B[i] + (s.B[i + 1] - s.B[i]) * w) * size * size / n;
    }
    return sum * rate * life;
}
foreach (var (name, look, src, rate, life) in new[] { ("Twin-Boar", boar, ks1, 1.25 * 160, 0.55), ("ion", dawnLook, ion, 350.0, 0.175) })
{
    double want = ParticleLight(src, rate, life), got = Light(look.At(1, 1)) * PlumeShape.Spread;
    Check(got > 0.6 * want && got < 1.6 * want, $"{name}: the flame's light is its particles' ({got:F2} against {want:F2})");
}

/* Steady: one setting is one flame, however often it is drawn. */
Check(ReferenceEquals(boar.At(0.6, 0.6), boar.At(0.6, 0.6)), "a steady engine is drawn from one worked-out flame");
Check(ReferenceEquals(boar.At(0.6, 0.6), boar.At(0.59, 0.59)), "a throttle that wobbles within the record's own rounding draws the same flame");
var lit1 = boar.At(0.73, 0.73);
bool same = true, sane2 = true;
for (int i = 0; i < PlumeShape.Puffs; i++)
{
    var p = lit1.PuffAt(i);
    same &= p.Equals(lit1.PuffAt(i));
    foreach (double v in new double[] { p.Along, p.HalfLength, p.Radius, p.R, p.G, p.B, p.Spacing })
        sane2 &= !double.IsNaN(v) && !double.IsInfinity(v) && v >= 0;
    sane2 &= p.Along <= lit1.LengthM && p.Radius > 0;
}
Check(same && sane2, "every puff is finite, inside the flame, and the same each time");
var steadyShape = new PlumeShape(lit1);
Check(steadyShape.LengthM == lit1.LengthM && steadyShape.PuffAt(3).Equals(lit1.PuffAt(3)), "a shape made from it draws its puffs");

/* Odd settings give no flame rather than a broken one. */
var noLife = Ksp("noLife", PlumeInput.Throttle, 1, 0, 0, 0, 10, 10, 10, 0, 0, 0, Enumerable.Repeat(new[] { 1.0, 1, 1, 1 }, 5).ToArray());
Check(new PlumeLook(new[] { noLife }).At(1, 1) == null, "particles that live no time show nothing");
var resting = Ksp("resting", PlumeInput.Throttle, 1, 0, 1, 1, 30, 30, 0, 0, 0, 0, Enumerable.Repeat(new[] { 1.0, 0.5, 0.2, 1 }, 5).ToArray());
var stillLit = new PlumeLook(new[] { resting }).At(1, 1);
Check(stillLit != null && stillLit.LengthM == 0.5 && Peak(stillLit) > 0 && Peak(stillLit) < 1e3, "particles that do not move are a glow at the nozzle");
Check(boar.At(double.NaN, double.NaN) == null, "a throttle that is not a number is off");

/* A force against the particles turns them before they die: the flame reaches where they turn, not where they end up. */
var turning = new PlumeLook(new[] { Ksp("turning", PlumeInput.Throttle, 1, 0, 1, 1, 30, 30, 20, -30, 0, 0, Enumerable.Repeat(new[] { 1.0, 0.5, 0.2, 1 }, 5).ToArray()) }).At(1, 1);
Check(turning != null && Math.Abs(turning.LengthM - (20.0 * 20 / 60 + 0.5)) < 1e-9, $"a flame pushed back reaches as far as its particles turn ({turning?.LengthM:F2} m)");
Check(Enumerable.Range(0, PlumeShape.Puffs).Any(i => turning.PuffAt(i).Along > 5.5 && turning.PuffAt(i).R > 0), "and is lit out there");
var backward = new PlumeLook(new[] { Ksp("backward", PlumeInput.Throttle, 1, 0, 1, 1, 30, 30, 20, -60, 0, 0, Enumerable.Repeat(new[] { 1.0, 0.5, 0.2, 1 }, 5).ToArray()) }).At(1, 1);
Check(backward != null && Math.Abs(backward.LengthM - (20.0 * 20 / 120 + 0.5)) < 1e-9, $"even when they end up behind the nozzle ({backward?.LengthM:F2} m)");

/* SmokeAt, as fx_smokeTrail_light sets it up: thrown out at 50 m/s, held back to 4 m/s, growing and fading over 3 to 4 s. */
SmokeSource LightSmoke(bool forces = true, bool cone = true)
{
    var s = new SmokeSource
    {
        Name = "fx_smokeTrail_light", Input = PlumeInput.LegacyRunning, Rate = 50, LifeMin = 3, LifeMax = 4, SizeMin = 3, SizeMax = 4,
        SpeedMin = 50, SpeedMax = 50, ShapeAt = new DVec3(0, -0.5, 0), ShapeTurn = new DQuat(Math.Sqrt(0.5), 0, 0, Math.Sqrt(0.5)),
        Radius = cone ? 0.5 : 0, Cone = cone, Limit = 4, Dampen = 0.05, SpinMin = 0, SpinMax = 2.618, MostOfView = 0.5,
    };
    if (forces)
    {
        s.ForceMin = new DVec3(-3, -6, -3);
        s.ForceMax = new DVec3(3, 0, 3);
    }
    double[] at = { 0, 0.005, 0.015, 0.25, 0.415, 0.75, 1 }, alpha = { 0, 0, 0.039, 0.18, 0.039, 0.039, 0 };
    for (int k = 0; k < SmokeSource.Keys; k++)
    {
        double f = (double)k / (SmokeSource.Keys - 1);
        s.SizeLo[k] = s.SizeHi[k] = 1 + 3.649 * f;
        int i = 0;
        while (i < at.Length - 2 && f > at[i + 1]) i++;
        double a = alpha[i] + (alpha[i + 1] - alpha[i]) * (f - at[i]) / (at[i + 1] - at[i]);
        for (int c = 0; c < 3; c++) s.LifeLo[k * 4 + c] = s.LifeHi[k * 4 + c] = 1;
        s.LifeLo[k * 4 + 3] = s.LifeHi[k * 4 + 3] = (float)a;
    }
    return s;
}

/* A craft's samples over a smoke's life before `ut`, spaced as PastPlumes takes them, and how its one engine ran at each. */
int SmokeSamples(SmokeSource src, double ut, Func<double, DVec3> at, Func<double, DQuat> turn, Func<double, DQuat> carry, Func<double, double> thrust,
    out SmokeSample[] samples, out SmokeRun[] runs)
{
    double window = src.MostAgeS, step = Math.Max(0.1, window / 63);
    double start = Math.Floor((ut - window) / step) * step;
    int grid = (int)Math.Ceiling((ut - start) / step);
    while (grid > 0 && start + (grid - 1) * step >= ut) grid--;
    int count = grid + 1;
    samples = new SmokeSample[count];
    runs = new SmokeRun[count];
    for (int j = 0; j < count; j++)
    {
        double t = j < grid ? start + j * step : ut;
        samples[j] = new SmokeSample { Ut = t, Valid = t >= 0, At = at(t), Attitude = turn(t), Carry = carry(t) };
        if (!src.TryRun(thrust(t), thrust(t), out runs[j])) runs[j] = default;
    }
    return count;
}

DQuat StillTurn(double t) => DQuat.Identity;
var smLight = LightSmoke();
var smSwivel = new SmokeEmitter { Source = smLight, At = new DVec3(0, -0.574, 0), Turn = DQuat.Identity, Seed = SmokeTrail.SeedOf(4, 0, 0) };
smSwivel.Stride = SmokeTrail.StrideFor(smLight, 128);
List<SmokePuff> SmokeAt(in SmokeEmitter e, double ut, Func<double, DVec3> at, Func<double, DQuat> turn, Func<double, DQuat> carry, Func<double, double> thrust, int most = 128)
{
    var src = e.Source;
    int n = SmokeSamples(src, ut, at, turn, carry, thrust, out var samples, out var runs);
    var puffs = new List<SmokePuff>();
    SmokeTrail.Build(e, samples, runs, n, most, puffs);
    return puffs;
}

Check(!smLight.TryRun(1, 0, out _) && smLight.TryRun(1, 0.78, out var smSwivelRun) && Math.Abs(smSwivelRun.Life - 1.56) < 1e-9 && smSwivelRun.Size == smSwivelRun.Life && smSwivelRun.Rate == 1
    && smLight.TryRun(1, 1, out var smFullRun) && smFullRun.Life == 1.75 && smLight.TryRun(0.05, 0.05, out var smLowRun) && smLowRun.Life == 0.5,
    "a part's own smoke lives longer and grows bigger with thrust, as FXGroup.SetPower runs it");
var smFxSmoke = new SmokeSource { Name = "fx", Input = PlumeInput.Throttle, Rate = 50, LifeMin = 1, LifeMax = 2, SizeMin = 1, SizeMax = 1, Emission = new PlumeCurve(new[] { 0.0, 1 }, new[] { 0.0, 1 }) };
Check(smFxSmoke.TryRun(0.5, 0, out var smHalfRun) && smHalfRun.Rate == 0.5 && !smFxSmoke.TryRun(0.01, 0, out _) && Math.Abs(smFxSmoke.MostRate - 50) < 1e-9,
    "an effect's smoke thins with its emission curve, rounded down to whole particles");
Check(smLight.MostAgeS == 7 && smSwivel.Stride == 3, $"the longest a particle lives is {smLight.MostAgeS} s, so each drawn stands for {smSwivel.Stride} of the game's");
Check(Math.Abs(SmokeTrail.Stand(0.2f, 3) - (1 - 0.8 * 0.8 * 0.8)) < 1e-6 && SmokeTrail.Stand(0.2f, 1) == 0.2f, "and is as thick as that many over one another");

/* The smoke's colour: the material's own, or in flight what the game's smoke control sets by the air. */
var smTint = new float[4];
var smOwn = new SmokeSource();
smOwn.Tint[0] = smOwn.Tint[1] = smOwn.Tint[2] = 0.709f;
smOwn.Tint[3] = 0.502f;
Check(smOwn.TintIn(0, smTint) && smTint[0] == 0.709f && smTint[3] == 0.502f, "smoke with no control keeps its material's colour, in any air");
var smAir = new SmokeSource { AirFade = true, FadeStartDns = 0.06089431, FadeEndDns = 0.001362253, MaxAlpha = 0.9f };
smAir.Tint[3] = 0.502f;
Check(smAir.TintIn(1.2, smTint) && smTint[0] == 1 && smTint[1] == 1 && smTint[2] == 1 && smTint[3] == 0.9f, "at sea level the control draws it white at 0.9, whatever the material holds");
Check(smAir.TintIn(0.03113, smTint) && Math.Abs(smTint[3] - 0.45f) < 0.01f, $"halfway through the thinning air it is half as thick ({smTint[3]:F3})");
Check(!smAir.TintIn(0.00137, smTint) && !smAir.TintIn(0, smTint), "where the air is all but gone the control hides it");
var smFade = new SmokeSource { AirFade = true, FadeToColour = true, FadeStartDns = 0.06, FadeEndDns = 0, MaxAlpha = 0.8f };
smFade.Faded[0] = 0.2f;
Check(smFade.TintIn(0.03, smTint) && Math.Abs(smTint[0] - 0.5f) < 1e-6 && Math.Abs(smTint[3] - 0.4f) < 1e-6, "and fades each channel toward its faded colour where asked");

/* How far a particle gets: held back to 4 m/s, a thirtieth of the excess lost at a time. */
var smPlain = LightSmoke(false, false);
double smReach = -smPlain.PathAt(0, 3).Y - 0.5, smExpect = 4 * 3 + 46 / (30 * Math.Log(1 / 0.95)) * (1 - Math.Pow(0.95, 90));
Check(Math.Abs(smReach - smExpect) < 1.5 && Math.Abs(smPlain.PathAt(0, 3).X) < 1e-6 && Math.Abs(smPlain.PathAt(0, 3).Z) < 1e-6,
    $"a particle thrown at 50 m/s and held to 4 m/s is {smReach:F1} m out after 3 s ({smExpect:F1} m), straight out of the nozzle");

/* A craft at rest burning at full thrust. */
DVec3 AtRest(double t) => new DVec3(600000, 0, 0);
DQuat NoCarry(double t) => DQuat.Identity;
var smSteady = SmokeAt(smSwivel, 20, AtRest, StillTurn, NoCarry, t => 0.78);
int smAlive = smSteady.Count;
Check(smAlive > 70 && smAlive <= 128, $"a steady burn keeps {smAlive} particles drawn");
bool smBelow = smSteady.All(p => p.At.Y < 0 && p.A > 0 && p.A <= 1 && p.Size > 0);
var smYoung = smSteady.Take(smAlive / 3).ToList();
var smOld = smSteady.Skip(2 * smAlive / 3).ToList();
Check(smBelow && smOld.Average(p => -p.At.Y) > smYoung.Average(p => -p.At.Y) + 5 && smOld.Average(p => p.Size) > 2 * smYoung.Average(p => p.Size),
    $"they trail away below the nozzle, the older further ({smOld.Average(p => -p.At.Y):F0} m against {smYoung.Average(p => -p.At.Y):F0} m) and bigger");
Check(smSteady.Zip(smSteady.Skip(1), (a, b) => a.Particle > b.Particle).All(x => x), "newest first");

/* The same particle in the smNext frame is where it smWas, moved on a little. */
var smNext = SmokeAt(smSwivel, 20.02, AtRest, StillTurn, NoCarry, t => 0.78);
var smWas = smSteady.ToDictionary(p => p.Particle);
int smKept = 0;
double smJump = 0;
foreach (var p in smNext)
{
    if (!smWas.TryGetValue(p.Particle, out var q)) continue;
    smKept++;
    smJump = Math.Max(smJump, (p.At - q.At).Magnitude);
}
Check(smKept > 0.95 * Math.Min(smNext.Count, smSteady.Count) && smJump < 50 * 0.02 + 0.05, $"a frame later {smKept} are the same particles, none moved more than {smJump:F2} m");

/* The engine stops at 10 s: what it left fades away, and nothing new comes. */
var smAfter = SmokeAt(smSwivel, 12, AtRest, StillTurn, NoCarry, t => t < 10 ? 0.78 : 0);
var smGone = SmokeAt(smSwivel, 17.1, AtRest, StillTurn, NoCarry, t => t < 10 ? 0.78 : 0);
Check(smAfter.Count > 30 && smAfter.All(p => p.Particle * 3.0 / 50 <= 10 + 1e-9) && smGone.Count == 0,
    $"two seconds after the engine stops {smAfter.Count} older particles linger, none newer; past their longest life none");

/* Climbing at 100 m/s: the smoke is left behind where it smWas thrown out. */
var smClimb = SmokeAt(smSwivel, 20, t => new DVec3(600000, 100 * t, 0), StillTurn, NoCarry, t => 0.78);
Check(smClimb.Count > 70 && smClimb.Min(p => p.At.Y) < -400 && smClimb.Last().At.Y < -300, $"climbing at 100 m/s the oldest smoke is {-smClimb.Min(p => p.At.Y):F0} m below");

/* Standing on a smTurning body: the air turns with it, so the smoke is as it is at rest. */
double smSpin = 0.01;
var smAxis = new DVec3(0, 0, 1);
var smTurning = SmokeAt(smSwivel, 20, t => DQuat.FromRotationVector(smAxis * (smSpin * t)).Rotate(AtRest(t)), t => DQuat.FromRotationVector(smAxis * (smSpin * t)),
    t => DQuat.FromRotationVector(smAxis * (smSpin * (20 - t))), t => 0.78);
double smOff = 0;
foreach (var p in smTurning) smOff = Math.Max(smOff, (p.At - smWas[p.Particle].At).Magnitude);
Check(smTurning.Count == smSteady.Count && smOff < 0.05, $"smoke beside a craft standing on a turning world is where it is beside one at rest ({smOff:F3} m off)");
var smUnturned = SmokeAt(smSwivel, 20, t => DQuat.FromRotationVector(smAxis * (smSpin * t)).Rotate(AtRest(t)), t => DQuat.FromRotationVector(smAxis * (smSpin * t)), NoCarry, t => 0.78);
Check(smUnturned.Max(p => (p.At - smWas[p.Particle].At).Magnitude) > 100, "without the air's turn it would be left far behind");

/* Capped: the newest are smKept. */
var smFew = SmokeAt(smSwivel, 20, AtRest, StillTurn, NoCarry, t => 0.78, 10);
Check(smFew.Count == 10 && smFew.Select(p => p.Particle).SequenceEqual(smSteady.Take(10).Select(p => p.Particle)), "past its cap an emitter draws only its newest");

/* Before the history starts there is nothing to draw from. */
var smEarly = SmokeAt(smSwivel, 2, AtRest, StillTurn, NoCarry, t => 0.78);
Check(smEarly.All(p => p.Particle * 3.0 / 50 >= 0), "no particle is drawn from before the record");

/* What it costs: two emitters drawn in full, read from 72 samples. */
var smMedium = LightSmoke();
var smFlea = new SmokeEmitter { Source = smMedium, At = new DVec3(0, -0.68, 0), Turn = DQuat.Identity, Seed = SmokeTrail.SeedOf(5, 0, 0), Row = 0, Stride = 3 };
int smNCost = SmokeSamples(smLight, 20, t => new DVec3(600000, 100 * t, 0), StillTurn, NoCarry, t => 0.78, out var smCostSamples, out var smCostRuns);
var smSink = new List<SmokePuff>();
/* Long enough for the JIT to settle on its optimised code, as a game that has been running has. */
var warm = System.Diagnostics.Stopwatch.StartNew();
while (warm.ElapsedMilliseconds < 600) { smSink.Clear(); SmokeTrail.Build(smSwivel, smCostSamples, smCostRuns, smNCost, 128, smSink); SmokeTrail.Build(smFlea, smCostSamples, smCostRuns, smNCost, 128, smSink); }
var smWatch = System.Diagnostics.Stopwatch.StartNew();
const int Rounds = 2000;
for (int i = 0; i < Rounds; i++) { smSink.Clear(); SmokeTrail.Build(smSwivel, smCostSamples, smCostRuns, smNCost, 128, smSink); SmokeTrail.Build(smFlea, smCostSamples, smCostRuns, smNCost, 128, smSink); }
smWatch.Stop();
Console.WriteLine($"     smoke of two engines: {smSink.Count} particles from {smNCost} samples in {smWatch.Elapsed.TotalMilliseconds * 1000 / Rounds:F0} us on this machine");

/* How far a plume reaches from its nozzle, which a command camera's clip planes keep round its stand-in. */
bool Covers(PlumeShape shape)
{
    double reach = shape.ReachM();
    for (int i = 0; i < PlumeShape.Puffs; i++)
    {
        var puff = shape.PuffAt(i);
        PlumeShape.Seen(puff, 1, shape.EndOn, out double sideHalf, out _);
        PlumeShape.Seen(puff, 0, shape.EndOn, out double endHalf, out _);
        double corner = Math.Sqrt(Math.Max(sideHalf, endHalf) * Math.Max(sideHalf, endHalf) + puff.Radius * puff.Radius);
        if (Math.Abs(puff.Along) + corner > reach + 1e-9) return false;
    }
    return true;
}
var reachFull = At(mainsail, 1, 0);
var reachLow = At(mainsail, 0.2, 0);
Check(Covers(reachFull) && Covers(reachLow) && Covers(At(swivel, 1, 1)) && Covers(At(terrier, 0.5, 0)),
    "reach: every corner of every puff lies within it, seen from any side");
Check(reachFull.ReachM() >= reachFull.LengthM, "reach: at least the plume's own length");
Check(reachFull.ReachM() > reachLow.ReachM(), "reach: a full throttle flame reaches further than a low one");
Check(reachFull.ReachM() < 3 * reachFull.LengthM, "reach: not far past the flame's own length");
Check(CommandCameraMath.ClipRadius(12, 0) == 12, "clip radius: a craft with no plume keeps its model's");
Check(CommandCameraMath.ClipRadius(12, 40) == 40, "clip radius: a flame longer than the craft is kept");
Check(CommandCameraMath.ClipRadius(12, 5) == 12, "clip radius: a short flame changes nothing");
Check(CommandCameraMath.ClipRadius(12, double.NaN) == 12, "clip radius: no reach known keeps the model's");

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
