using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * One smoke effect of an engine as the game sets it up: a ParticleSystem
     * prefab that leaves its particles where they were thrown out, drifting
     * and growing as they fade. Read from the prefab once (PlumeSources), in
     * the emitter's own axes. Unity-free.
     */
    internal sealed class SmokeSource
    {
        /* Life is sampled at this many evenly spaced ages from birth to death. */
        public const int Keys = 33;
        /* A path is kept at steps of this many seconds of age. */
        public const double PathStepS = 0.05;
        /* The game moves particles a frame at a time; their paths are worked out in steps this long. */
        public const double SimStepS = 1.0 / 60;
        /* Ways a particle can leave the nozzle: enough that no pattern shows in a trail. */
        public const int Paths = 24;

        public string Name;
        public PlumeInput Input;
        public PlumeCurve Emission = PlumeCurve.One, Energy = PlumeCurve.One;
        /* Particles a second, and their life in seconds, start size in metres and start speed in m/s, each as a range. */
        public double Rate, LifeMin, LifeMax, SizeMin, SizeMax, SpeedMin, SpeedMax;
        /* The emitter's shape: where it sits and how it is turned in the emitter's axes, its mouth's radius, a cone's angle and how deep a cone volume reaches. */
        public DVec3 ShapeAt;
        public DQuat ShapeTurn = DQuat.Identity;
        public double Radius, AngleDeg, Length, RadiusThickness = 1;
        public bool Cone, Volume;
        /* A force on each particle, picked per particle between these, in the emitter's axes. */
        public DVec3 ForceMin, ForceMax;
        /* A speed it cannot keep above, and the share of the excess it loses each thirtieth of a second (ParticleSystem.LimitVelocityOverLifetimeModule). */
        public double Limit = double.PositiveInfinity, Dampen;
        /* The emitter's own scale, which sizes its shape and its particles but not their speeds. */
        public double Scale = 1;
        /* Its size over life, as multiples of its start size, between two curves picked per particle. */
        public readonly double[] SizeLo = Ones(), SizeHi = Ones();
        /* Its colour at birth, between two picked per particle, and over life, likewise, RGBA. */
        public readonly float[] StartLo = { 1, 1, 1, 1 }, StartHi = { 1, 1, 1, 1 };
        public readonly float[] LifeLo = White(), LifeHi = White();
        /* Its turn at birth and its spin, radians and radians a second, and the share spinning the other way. */
        public double TurnMin, TurnMax, SpinMin, SpinMax, Flip;
        /* The most of the picture's height one particle may cover (ParticleSystemRenderer.maxParticleSize). */
        public double MostOfView = double.PositiveInfinity;
        /* The material's colour (_TintColor), RGBA. */
        public readonly float[] Tint = { 1, 1, 1, 1 };
        /*
         * Whether the game sets that colour by the air round the craft instead
         * (SmokeTrailControl): as thick as MaxAlpha from FadeStartDns kg/m³
         * up, thinning to none at FadeEndDns, toward Faded where FadeToColour.
         */
        public bool AirFade, FadeToColour;
        public double FadeStartDns, FadeEndDns;
        public float MaxAlpha = 1;
        public readonly float[] Faded = { 0, 0, 0, 0 };

        private SmokePath[] _paths;
        private double _mostLife = double.NaN, _mostRate = double.NaN;

        private static double[] Ones()
        {
            var a = new double[Keys];
            for (int i = 0; i < Keys; i++) a[i] = 1;
            return a;
        }

        private static float[] White()
        {
            var a = new float[Keys * 4];
            for (int i = 0; i < a.Length; i++) a[i] = 1;
            return a;
        }

        public bool Works => Rate > 0 && LifeMax > 0 && SizeMax > 0 && !double.IsInfinity(Rate) && !double.IsInfinity(LifeMax);

        /* The material's colour in air of `density` kg/m³, into `rgba`: false where the game hides the smoke for want of air. */
        public bool TintIn(double density, float[] rgba)
        {
            if (!AirFade)
            {
                Array.Copy(Tint, rgba, 4);
                return true;
            }
            double span = FadeStartDns - FadeEndDns;
            double share = span != 0 ? Math.Max(0, Math.Min(1, (density - FadeEndDns) / span)) : 0;
            if (!(share > 0.001)) return false;
            float f = (float)share;
            if (FadeToColour)
                for (int i = 0; i < 4; i++) rgba[i] = Faded[i] + (MaxAlpha - Faded[i]) * f;
            else
            {
                rgba[0] = rgba[1] = rgba[2] = 1;
                rgba[3] = MaxAlpha * f;
            }
            return true;
        }

        /*
         * How the game runs it at a throttle and thrust, as PlumeLit.TryRun
         * runs a flame: false while it throws out nothing. Under ModuleEngines
         * its group grows its particles' life and size (FXGroup.SetPower);
         * under ModuleEnginesFX its emission and energy curves set its rate
         * and life (PrefabParticleFX.OnEvent).
         */
        public bool TryRun(double throttle, double thrust, out SmokeRun run)
        {
            run = new SmokeRun { Rate = 1, Life = 1, Size = 1 };
            switch (Input)
            {
                case PlumeInput.LegacyRunning:
                    if (!(thrust > 0)) return false;
                    run.Life = run.Size = Math.Max(0.5, Math.Min(1.75, 2 * thrust));
                    return true;
                case PlumeInput.LegacyPower:
                    if (!(throttle > 1e-5)) return false;
                    run.Life = run.Size = 0.45 + 0.75 * Math.Min(1, throttle);
                    return true;
                default:
                    double p = Input == PlumeInput.Thrust ? thrust : throttle;
                    if (!(p > 0)) return false;
                    /* The game rounds the emission down to whole particles. */
                    run.Rate = Math.Floor(Rate * Emission.At(Math.Min(1, p))) / Rate;
                    run.Life = Energy.At(Math.Min(1, p));
                    return run.Rate > 0 && run.Life > 0 && !double.IsInfinity(run.Rate) && !double.IsInfinity(run.Life);
            }
        }

        /* The longest any particle lives, at any throttle and thrust. */
        public double MostAgeS
        {
            get
            {
                if (double.IsNaN(_mostLife)) Most();
                return LifeMax * _mostLife;
            }
        }

        /* The most particles a second, at any throttle and thrust. */
        public double MostRate
        {
            get
            {
                if (double.IsNaN(_mostRate)) Most();
                return Rate * _mostRate;
            }
        }

        private void Most()
        {
            _mostLife = 0;
            _mostRate = 0;
            for (int i = 1; i <= 64; i++)
            {
                double p = i / 64.0;
                if (!TryRun(p, p, out var run)) continue;
                _mostLife = Math.Max(_mostLife, run.Life);
                _mostRate = Math.Max(_mostRate, run.Rate);
            }
        }

        /* Where a particle that left by path `i` is, `age` seconds on, from where it left, in the emitter's axes. */
        public DVec3 PathAt(int i, double age)
        {
            if (_paths == null) _paths = SmokePath.Make(this);
            return _paths[i % _paths.Length].At(age);
        }
    }

    /* How hard a smoke effect runs at one instant: its rate, life and size as multiples of the prefab's. */
    internal struct SmokeRun
    {
        public double Rate, Life, Size;
    }

    /*
     * One way a particle leaves the nozzle and moves on: where on the
     * emitter's mouth it starts, the way it is thrown, and the force on it,
     * stepped as the game steps it, frame by frame: force, then the speed
     * limit's damping, then the move.
     */
    internal sealed class SmokePath
    {
        private readonly float[] _x, _y, _z;

        private SmokePath(int n)
        {
            _x = new float[n];
            _y = new float[n];
            _z = new float[n];
        }

        public DVec3 At(double age)
        {
            double at = Math.Max(0, age) / SmokeSource.PathStepS;
            int i = Math.Min(_x.Length - 2, (int)at);
            double s = Math.Min(1, at - i);
            return new DVec3(_x[i] + (_x[i + 1] - _x[i]) * s, _y[i] + (_y[i + 1] - _y[i]) * s, _z[i] + (_z[i + 1] - _z[i]) * s);
        }

        public static SmokePath[] Make(SmokeSource s)
        {
            var random = new Random(StableHash(s.Name));
            int n = (int)Math.Ceiling(s.MostAgeS / SmokeSource.PathStepS) + 2;
            int sub = (int)Math.Round(SmokeSource.PathStepS / SmokeSource.SimStepS);
            double dt = SmokeSource.PathStepS / sub;
            /* The game takes the damping per thirtieth of a second, whatever its frame rate. */
            double damp = s.Dampen > 0 ? 1 - Math.Pow(1 - Math.Min(1, s.Dampen), dt * 30) : 0;
            var paths = new SmokePath[SmokeSource.Paths];
            for (int p = 0; p < paths.Length; p++)
            {
                var path = paths[p] = new SmokePath(n);
                Leave(s, random, out var at, out var v);
                var force = new DVec3(Pick(s.ForceMin.X, s.ForceMax.X, random), Pick(s.ForceMin.Y, s.ForceMax.Y, random), Pick(s.ForceMin.Z, s.ForceMax.Z, random));
                for (int i = 0; i < n; i++)
                {
                    path._x[i] = (float)at.X;
                    path._y[i] = (float)at.Y;
                    path._z[i] = (float)at.Z;
                    for (int k = 0; k < sub; k++)
                    {
                        v = v + force * dt;
                        double speed = v.Magnitude;
                        if (speed > s.Limit && damp > 0) v = v * (1 - damp * (speed - s.Limit) / speed);
                        at = at + v * dt;
                    }
                }
            }
            return paths;
        }

        /* Where on the mouth a particle starts, and its velocity, as the game's cone and disc shapes throw them. */
        private static void Leave(SmokeSource s, Random random, out DVec3 at, out DVec3 v)
        {
            double inner = 1 - Math.Max(0, Math.Min(1, s.RadiusThickness));
            double out01 = Math.Sqrt(inner * inner + (1 - inner * inner) * random.NextDouble());
            double around = 2 * Math.PI * random.NextDouble();
            var radial = new DVec3(Math.Cos(around), Math.Sin(around), 0);
            var start = radial * (s.Radius * out01);
            var way = new DVec3(0, 0, 1);
            if (s.Cone)
            {
                /* A cone tilts each particle outwards with how far out it starts, by its whole angle at the rim. */
                double tan = Math.Tan(Math.Max(0, Math.Min(89, s.AngleDeg)) * Math.PI / 180);
                way = (way + radial * (out01 * tan)).Normalized;
                if (s.Volume) start = start + way * (s.Length * random.NextDouble());
            }
            at = (s.ShapeAt + s.ShapeTurn.Rotate(start)) * s.Scale;
            v = s.ShapeTurn.Rotate(way) * Pick(s.SpeedMin, s.SpeedMax, random);
        }

        private static double Pick(double lo, double hi, Random random) => lo + (hi - lo) * random.NextDouble();

        private static int StableHash(string name)
        {
            unchecked
            {
                int h = (int)2166136261;
                foreach (char c in name ?? "") h = (h ^ c) * 16777619;
                return h;
            }
        }
    }

    /* A craft's state at one instant, as the smoke of its engines needs it, in the ring's axes. */
    internal struct SmokeSample
    {
        public double Ut;
        public bool Valid;
        /* Its centre of mass about its body's centre, its turn, and its centre of mass about its root part. */
        public DVec3 At;
        public DQuat Attitude;
        public DVec3 Com;
        /* What carries a point fixed in the air then to where it is at the instant shown: the body's turn in between, where the air turns with it. */
        public DQuat Carry;
    }

    /* One smoke effect on one stand-in: where its emitter is, in the craft's root part's axes. */
    internal struct SmokeEmitter
    {
        public SmokeSource Source;
        public DVec3 At;
        public DQuat Turn;
        /* Its row of how it ran at each sample. */
        public int Row;
        public ulong Seed;
        /* Each particle drawn stands for this many of the game's. */
        public int Stride;
    }

    /* One particle to draw, in the craft's root part's axes at the instant shown. */
    internal struct SmokePuff
    {
        /* Which of the emitter's particles it is: the same one from frame to frame. */
        public long Particle;
        public DVec3 At;
        public double Size, Angle;
        public float R, G, B, A;
    }

    /*
     * The smoke of a craft's engines at an instant, worked out from the
     * history alone: every particle still alive then was thrown out at an
     * earlier instant, from where the nozzle was then, as hard as the engine
     * ran then, and has drifted and grown since in the air it was left in.
     * Particles are thrown out on a fixed grid of instants, each with its own
     * lasting chances, so the same particle is drawn the same in every frame
     * it lives.
     */
    internal static class SmokeTrail
    {
        /* Below this alpha a particle is not drawn. */
        private const float Faint = 1f / 512;

        /* Each sample's emitter, carried to the instant shown, for the emitter being built. */
        private static DVec3[] s_at = new DVec3[0];
        private static DQuat[] s_turn = new DQuat[0];

        /* How many of the game's particles each drawn one stands for, so one emitter draws no more than `most`. */
        public static int StrideFor(SmokeSource s, int most)
        {
            double alive = s.MostRate * s.MostAgeS;
            if (!(alive > 0) || double.IsInfinity(alive)) return 1;
            return Math.Max(1, (int)Math.Ceiling(alive / Math.Max(1, most)));
        }

        /*
         * The particles of `e` at `samples[count - 1].Ut`, newest first, at
         * most `most` of them, into `into`. `samples` run oldest first, evenly
         * spaced but for the last, and `runs` hold how each emitter ran at
         * each, `count` to an emitter, a rate of 0 where it threw out nothing.
         */
        public static int Build(in SmokeEmitter e, SmokeSample[] samples, SmokeRun[] runs, int count, int most, List<SmokePuff> into)
        {
            var s = e.Source;
            if (count < 2 || s == null || !s.Works || !(s.MostRate > 0)) return 0;
            var now = samples[count - 1];
            if (!now.Valid) return 0;
            double ut = now.Ut, first = samples[0].Ut;
            double grid = e.Stride / s.MostRate;
            long newest = (long)Math.Floor(ut / grid), oldest = (long)Math.Ceiling((ut - s.MostAgeS) / grid);
            var back = now.Attitude.Conjugate;
            int added = 0, row = e.Row * count;
            if (s_at.Length < count)
            {
                s_at = new DVec3[count];
                s_turn = new DQuat[count];
            }
            for (int j = 0; j < count; j++)
                if (samples[j].Valid) s_at[j] = Emitter(samples[j], e, out s_turn[j]);
            for (long k = newest; k >= oldest && added < most; k--)
            {
                double born = k * grid;
                if (born < first || born > ut) continue;
                int j = Span(samples, count, born);
                var a = samples[j];
                var b = samples[j + 1];
                if (!a.Valid || !b.Valid) continue;
                double span = b.Ut - a.Ut, f = span > 0 ? (born - a.Ut) / span : 0;
                int at = f > 0.5 ? j + 1 : j;
                var run = runs[row + at];
                if (Chance(e.Seed, k, 1) >= run.Rate) continue;
                double age = ut - born;
                double life = (s.LifeMin + (s.LifeMax - s.LifeMin) * Chance(e.Seed, k, 2)) * run.Life;
                if (!(age < life)) continue;
                double through = age / life;
                float pick = (float)Chance(e.Seed, k, 6), over = (float)Chance(e.Seed, k, 7);
                Key(through, SmokeSource.Keys, out int at0, out float part);
                float alpha = Stand(Mix(s.StartLo[3], s.StartHi[3], pick) * Mix(Key(s.LifeLo, at0, 3, part), Key(s.LifeHi, at0, 3, part), over), e.Stride);
                if (!(alpha >= Faint)) continue;
                double lo = s.SizeLo[at0] + (s.SizeLo[at0 + 1] - s.SizeLo[at0]) * part, hi = s.SizeHi[at0] + (s.SizeHi[at0 + 1] - s.SizeHi[at0]) * part;
                double size = (s.SizeMin + (s.SizeMax - s.SizeMin) * Chance(e.Seed, k, 5)) * run.Size * (lo + (hi - lo) * Chance(e.Seed, k, 4)) * s.Scale;
                if (!(size > 0)) continue;
                float r = Mix(s.StartLo[0], s.StartHi[0], pick) * Mix(Key(s.LifeLo, at0, 0, part), Key(s.LifeHi, at0, 0, part), over);
                float g = Mix(s.StartLo[1], s.StartHi[1], pick) * Mix(Key(s.LifeLo, at0, 1, part), Key(s.LifeHi, at0, 1, part), over);
                float bl = Mix(s.StartLo[2], s.StartHi[2], pick) * Mix(Key(s.LifeLo, at0, 2, part), Key(s.LifeHi, at0, 2, part), over);

                /* The nozzle then, carried to now with the air. */
                var nozzle = s_at[j] + (s_at[j + 1] - s_at[j]) * f;
                var turn = Blend(s_turn[j], s_turn[j + 1], f);
                var world = nozzle + turn.Rotate(s.PathAt((int)(Chance(e.Seed, k, 3) * SmokeSource.Paths), age));
                double spin = s.SpinMin + (s.SpinMax - s.SpinMin) * Chance(e.Seed, k, 8);
                if (Chance(e.Seed, k, 9) < s.Flip) spin = -spin;
                into.Add(new SmokePuff
                {
                    Particle = k,
                    At = now.Com + back.Rotate(world - now.At),
                    Size = size,
                    Angle = s.TurnMin + (s.TurnMax - s.TurnMin) * Chance(e.Seed, k, 10) + spin * age,
                    R = r, G = g, B = bl, A = alpha,
                });
                added++;
            }
            return added;
        }

        /* The emitter at a sample, carried with the air to the instant shown, and its turn. */
        private static DVec3 Emitter(in SmokeSample s, in SmokeEmitter e, out DQuat turn)
        {
            turn = s.Carry * s.Attitude * e.Turn;
            return s.Carry.Rotate(s.At + s.Attitude.Rotate(e.At - s.Com));
        }

        /* Between two turns a tenth of a second apart, close enough to a slerp. */
        private static DQuat Blend(in DQuat a, in DQuat b, double f)
        {
            double sign = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W < 0 ? -1 : 1;
            return new DQuat(a.X + (sign * b.X - a.X) * f, a.Y + (sign * b.Y - a.Y) * f, a.Z + (sign * b.Z - a.Z) * f, a.W + (sign * b.W - a.W) * f).Normalized;
        }

        /* The sample at or before `ut`, short of the last. */
        private static int Span(SmokeSample[] samples, int count, double ut)
        {
            if (count < 3) return 0;
            double step = samples[1].Ut - samples[0].Ut;
            int j = step > 0 ? (int)Math.Floor((ut - samples[0].Ut) / step) : 0;
            j = Math.Max(0, Math.Min(count - 2, j));
            while (j > 0 && samples[j].Ut > ut) j--;
            while (j < count - 2 && samples[j + 1].Ut <= ut) j++;
            return j;
        }

        /*
         * The alpha of `n` of the game's particles drawn over one another,
         * which is what one drawn particle stands for when each stands for
         * `n`.
         */
        public static float Stand(float alpha, int n)
        {
            if (n <= 1) return alpha;
            float clear = 1 - Math.Max(0, Math.Min(1, alpha)), through = 1;
            for (int i = 0; i < n; i++) through *= clear;
            return 1f - through;
        }

        private static float Mix(float a, float b, float t) => a + (b - a) * t;

        /* Where `f` from 0 to 1 falls among `keys` evenly spaced keys: the key before it, and how far on to the next. */
        private static void Key(double f, int keys, out int at, out float part)
        {
            double x = (f < 0 ? 0 : f > 1 ? 1 : f) * (keys - 1);
            at = Math.Min(keys - 2, (int)x);
            part = (float)(x - at);
        }

        private static float Key(float[] rgba, int at, int channel, float part)
        {
            float a = rgba[at * 4 + channel];
            return a + (rgba[(at + 1) * 4 + channel] - a) * part;
        }

        /* A chance from 0 to 1 of a particle's, the same every time it is asked. */
        public static double Chance(ulong seed, long particle, int which)
        {
            ulong z = seed ^ ((ulong)particle * 0x9E3779B97F4A7C15UL) ^ ((ulong)which * 0xD1B54A32D192ED03UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (z >> 11) * (1.0 / (1UL << 53));
        }

        public static ulong SeedOf(uint part, int engine, int source)
        {
            ulong z = ((ulong)part << 24) ^ ((ulong)(uint)engine << 8) ^ (ulong)(uint)source;
            return (z + 0x9E3779B97F4A7C15UL) * 0xBF58476D1CE4E5B9UL;
        }
    }
}
