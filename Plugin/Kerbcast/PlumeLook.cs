using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * One of an engine's FX curves as the game evaluates it (FXCurve): a
     * single value, or keys joined with flat tangents and held past either
     * end. Unity-free.
     */
    internal sealed class PlumeCurve
    {
        public static readonly PlumeCurve One = new PlumeCurve(1);

        private readonly double _constant;
        private readonly double[] _t, _v;

        public PlumeCurve(double constant) => _constant = constant;

        /* Keys in any order; none is a curve of 1. */
        public PlumeCurve(IList<double> times, IList<double> values)
        {
            int n = Math.Min(times?.Count ?? 0, values?.Count ?? 0);
            if (n == 0)
            {
                _constant = 1;
                return;
            }
            var order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(order, (a, b) => times[a].CompareTo(times[b]));
            _t = new double[n];
            _v = new double[n];
            for (int i = 0; i < n; i++)
            {
                _t[i] = times[order[i]];
                _v[i] = values[order[i]];
            }
        }

        public double At(double x)
        {
            if (_t == null) return _constant;
            if (!(x > _t[0])) return _v[0];
            int last = _t.Length - 1;
            if (x >= _t[last]) return _v[last];
            int i = 0;
            while (x >= _t[i + 1]) i++;
            double span = _t[i + 1] - _t[i];
            double s = span > 0 ? (x - _t[i]) / span : 1;
            return _v[i] + (_v[i + 1] - _v[i]) * s * s * (3 - 2 * s);
        }
    }

    /* What sets how hard one of an engine's particle effects runs. */
    internal enum PlumeInput : byte
    {
        /* An effect of ModuleEnginesFX fed the throttle: its running effect. */
        Throttle,
        /* One fed the thrust over the most the engine gives: its power effect. */
        Thrust,
        /* A part's own running effect under ModuleEngines, grown with thrust (ModuleEngines.FXUpdate). */
        LegacyRunning,
        /* A part's own power effect under ModuleEngines, grown with throttle. */
        LegacyPower,
    }

    /*
     * One particle effect of an engine's flame as the game sets it up: what
     * each particle looks like over its life and how many there are. Light
     * is what one particle adds to the picture, its colour times how much of
     * its square it covers, so overlapping particles add up as the game's
     * additive particles do.
     */
    internal sealed class PlumeSource
    {
        /* Life is sampled at this many evenly spaced ages from birth to death: enough to follow a flame that lights within its first few hundredths. */
        public const int Keys = 33;

        public string Name;
        public PlumeInput Input;
        public PlumeCurve Emission = PlumeCurve.One, Energy = PlumeCurve.One, Speed = PlumeCurve.One;
        /* Particles a second, and their life in seconds. */
        public double RateMin, RateMax, LifeMin, LifeMax;
        /* Along the nozzle's axis: speed, m/s, and the force on it, m/s². */
        public double SpeedMps, ForceMps2;
        /* Sideways, averaged over particles: how far out they start, how fast they drift and the force on them. */
        public double SideM, SideMps, SideForceMps2;
        /* Where it starts along the axis, metres from the nozzle. */
        public double OffsetM;
        /* What the material adds for a white particle of full alpha, kept for the log. */
        public double MaterialR, MaterialG, MaterialB;
        /* Diameter in metres, and light, over life. */
        public readonly double[] Size = new double[Keys];
        public readonly double[] R = new double[Keys], G = new double[Keys], B = new double[Keys];

        /* How far out a point spread evenly over a ring from 1 - `thickness` to 1 lies, on average. */
        public static double MeanOut(double thickness)
        {
            if (!(thickness > 1e-6)) return 1;
            double inner = 1 - Math.Min(1, thickness);
            return 2.0 / 3.0 * (1 - inner * inner * inner) / (1 - inner * inner);
        }

        public bool Lights
        {
            get
            {
                for (int i = 0; i < Keys; i++)
                    if (R[i] + G[i] + B[i] > 1e-6) return true;
                return false;
            }
        }
    }

    /*
     * The flame of one engine type, from the particle effects the game draws
     * it with: its length, width, colour and brightness at each throttle and
     * thrust, worked out once for each step of either and kept.
     */
    internal sealed class PlumeLook
    {
        /* Throttle and thrust are taken in steps of this much of their range. */
        public const int Steps = 64;
        /* Flames kept before they are all worked out afresh: a climb through the air can visit many pairs of the two. */
        private const int MostKept = 512;

        private readonly PlumeSource[] _sources;
        private readonly Dictionary<int, PlumeLit> _lit = new Dictionary<int, PlumeLit>();

        public PlumeLook(IList<PlumeSource> sources)
        {
            var lit = new List<PlumeSource>();
            if (sources != null)
                foreach (var s in sources)
                    if (s != null && s.Lights) lit.Add(s);
            _sources = lit.ToArray();
        }

        /* False for an engine the game draws without any flame, such as a jet's faint smoke. */
        public bool Draws => _sources.Length > 0;

        public int Sources => _sources.Length;

        /* At `throttle` and a thrust of `thrust` of the engine's most, both 0 to 1; null when nothing shows. */
        public PlumeLit At(double throttle, double thrust)
        {
            if (_sources.Length == 0) return null;
            int t = Step(throttle), f = Step(thrust);
            int key = t * (Steps + 1) + f;
            if (_lit.TryGetValue(key, out var known)) return known;
            if (_lit.Count >= MostKept) _lit.Clear();
            return _lit[key] = PlumeLit.Of(_sources, (double)t / Steps, (double)f / Steps);
        }

        private static int Step(double x) => double.IsNaN(x) ? 0 : (int)Math.Round(Math.Max(0, Math.Min(1, x)) * Steps);
    }

    /* A flame at one throttle and thrust, as the puffs PlumeSheet draws. */
    internal sealed class PlumeLit
    {
        /* Brighter than this in any colour is white on any screen. */
        private const double MostLight = 8;

        private readonly PlumePuff[] _puffs;
        public readonly double LengthM;

        private PlumeLit(PlumePuff[] puffs, double length)
        {
            _puffs = puffs;
            LengthM = length;
        }

        public PlumePuff PuffAt(int i) => _puffs[i];

        /* One source as it runs at one setting. */
        private struct Running
        {
            public PlumeSource Source;
            public double Rate, Life, Speed, Grown;
        }

        internal static PlumeLit Of(PlumeSource[] sources, double throttle, double thrust)
        {
            var running = new List<Running>();
            double length = 0;
            foreach (var s in sources)
            {
                if (!TryRun(s, throttle, thrust, out var r)) continue;
                running.Add(r);
                length = Math.Max(length, s.OffsetM + Furthest(r) + 0.5 * r.Grown * s.Size[PlumeSource.Keys - 1]);
            }
            if (running.Count == 0 || !(length > 0) || double.IsInfinity(length)) return null;
            var puffs = new PlumePuff[PlumeShape.Puffs];
            bool any = false;
            for (int i = 0; i < puffs.Length; i++)
            {
                PlumeShape.Span(i, out double from, out double to);
                double x = 0.5 * (from + to) * length, spacing = (to - from) * length;
                double r = 0, g = 0, b = 0, radius = 0, weight = 0, widest = 0;
                foreach (var run in running)
                {
                    if (!TryLight(run, x - run.Source.OffsetM, out double cr, out double cg, out double cb, out double half)) continue;
                    r += cr;
                    g += cg;
                    b += cb;
                    double w = cr + cg + cb;
                    radius += w * half;
                    weight += w;
                    widest = Math.Max(widest, half);
                }
                radius = weight > 0 ? radius / weight : widest;
                if (!(radius > 0)) radius = 1e-3;
                /*
                 * Spread over the puff's soft width, the light per metre of flame
                 * is what the particles there give. A particle's texture already
                 * fades out at the edge of its square, so the puff ends there too.
                 */
                double across = PlumeShape.Spread * radius;
                puffs[i] = new PlumePuff
                {
                    Along = x,
                    HalfLength = PlumeShape.Overlap * spacing,
                    Radius = radius,
                    Spacing = spacing,
                    R = (float)Math.Min(MostLight, r / across),
                    G = (float)Math.Min(MostLight, g / across),
                    B = (float)Math.Min(MostLight, b / across),
                };
                any |= r + g + b > 0;
            }
            return any ? new PlumeLit(puffs, length) : null;
        }

        /* How the game runs `s` at a throttle and thrust (ModelMultiParticleFX, PrefabParticleFX, FXGroup.SetPower). */
        private static bool TryRun(PlumeSource s, double throttle, double thrust, out Running run)
        {
            run = new Running { Source = s, Grown = 1, Speed = s.SpeedMps };
            double life = 0.5 * (s.LifeMin + s.LifeMax);
            switch (s.Input)
            {
                case PlumeInput.LegacyRunning:
                case PlumeInput.LegacyPower:
                    double power;
                    if (s.Input == PlumeInput.LegacyRunning)
                    {
                        if (!(thrust > 0)) return false;
                        power = Math.Max(0.5, Math.Min(1.75, 2 * thrust));
                    }
                    else
                    {
                        if (!(throttle > 1e-5)) return false;
                        power = 0.45 + 0.75 * Math.Min(1, throttle);
                    }
                    run.Rate = 0.5 * (s.RateMin + s.RateMax);
                    run.Life = life * power;
                    run.Grown = power;
                    break;
                default:
                    double p = s.Input == PlumeInput.Thrust ? thrust : throttle;
                    if (!(p > 0)) return false;
                    double e = s.Emission.At(p);
                    /* The game rounds the emission down to whole particles. */
                    run.Rate = 0.5 * (Math.Floor(s.RateMin * e) + Math.Floor(s.RateMax * e));
                    run.Life = life * s.Energy.At(p);
                    run.Speed = s.SpeedMps * s.Speed.At(p);
                    break;
            }
            return run.Rate > 0 && run.Life > 0 && !double.IsInfinity(run.Rate) && !double.IsInfinity(run.Life);
        }

        private static double Reach(in Running r, double age) => Math.Max(0, r.Speed * age + 0.5 * r.Source.ForceMps2 * age * age);

        /* The furthest a particle gets in its life: where it turns, when a force against it stops it before it dies. */
        private static double Furthest(in Running r)
        {
            double f = r.Source.ForceMps2;
            if (f < 0 && r.Speed > 0 && -r.Speed / f < r.Life) return Reach(r, -r.Speed / f);
            return Reach(r, r.Life);
        }

        /* Each particle's life is taken in this many steps to find the ones over a point of the flame. */
        private const int AgeSteps = 64;

        /*
         * The light one source puts into each metre of flame at `x` from where
         * it starts, and the half width it is spread over there: every
         * particle whose square reaches `x`, each with the colour and size of
         * its own age, so the bright young ones that overlap the nozzle light
         * it as they do in the game.
         */
        private static bool TryLight(in Running r, double x, out double red, out double green, out double blue, out double half)
        {
            red = green = blue = half = 0;
            var s = r.Source;
            if (x < -0.5 * s.Size[0] * r.Grown || x > Furthest(r) + 0.5 * s.Size[PlumeSource.Keys - 1] * r.Grown) return false;
            double step = r.Life / AgeSteps, widths = 0, weight = 0;
            double from = Reach(r, 0);
            for (int i = 0; i < AgeSteps; i++)
            {
                double age = (i + 0.5) * step, f = age / r.Life;
                double to = Reach(r, (i + 1) * step);
                double size = Lerp(s.Size, f) * r.Grown;
                if (size > 0)
                {
                    /* The share of the particles born in this step whose centres lie within half their size of `x`. */
                    double lo = Math.Min(from, to), hi = Math.Max(from, to), share;
                    double near = x - 0.5 * size, far = x + 0.5 * size;
                    if (hi - lo < 1e-9) share = lo >= near && lo <= far ? 1 : 0;
                    else share = Math.Max(0, Math.Min(hi, far) - Math.Max(lo, near)) / (hi - lo);
                    if (share > 0)
                    {
                        /* Each lights a square as wide as it is, so over its width it adds its colour times its size to each metre. */
                        double count = r.Rate * step * share;
                        double cr = count * size * Lerp(s.R, f), cg = count * size * Lerp(s.G, f), cb = count * size * Lerp(s.B, f);
                        red += cr;
                        green += cg;
                        blue += cb;
                        double w = cr + cg + cb;
                        widths += w * (0.5 * size + s.SideM + s.SideMps * age + 0.5 * s.SideForceMps2 * age * age);
                        weight += w;
                    }
                }
                from = to;
            }
            if (!(weight > 0)) return false;
            half = widths / weight;
            return true;
        }

        private static double Lerp(double[] keys, double f)
        {
            double at = Math.Max(0, Math.Min(1, f)) * (keys.Length - 1);
            int i = Math.Min(keys.Length - 2, (int)at);
            return keys[i] + (keys[i + 1] - keys[i]) * (at - i);
        }
    }
}
