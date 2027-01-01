using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* What an engine throws out, which decides its plume's colour and proportions. */
    internal enum PlumeFamily : byte
    {
        /* Nothing that would show. */
        None,
        Liquid,
        Hydrogen,
        Solid,
        Mono,
        Ion,
        Nuclear,
        Jet,
    }

    /* One soft blob of a plume: where it sits along the axis from the nozzle, how far it reaches, and its light. */
    internal struct PlumePuff
    {
        public double Along, HalfLength, Radius;
        /* How much of the axis it stands for, which its brightness is worked out from. */
        public double Spacing;
        public float R, G, B;
    }

    /* One nozzle, from its engine's settings alone. */
    internal readonly struct PlumeNozzle
    {
        private const double SeaLevelKPa = 101.325;
        /* Exit area in square metres for each kN, for an engine whose efficiency does not say: a jet's pushes far more gently. */
        private const double RocketArea = 0.0015, JetArea = 0.004;
        /* No nozzle that works is smaller for its thrust than this. */
        private const double LeastArea = 0.0005;
        /* The soft edge starts a little outside the bell. */
        private const double Rim = 1.1;

        public readonly PlumeFamily Family;
        public readonly double RadiusM;
        /* Thrust over exit area, kPa. */
        public readonly double Push;
        public bool Works => Family != PlumeFamily.None && RadiusM > 0;

        private PlumeNozzle(PlumeFamily family, double radiusM, double push)
        {
            Family = family;
            RadiusM = radiusM;
            Push = push;
        }

        /*
         * A nozzle giving `share` of an engine's `thrustKn` in vacuum. Air
         * takes its own pressure times the exit area off a rocket's thrust,
         * so the efficiency lost between vacuum and sea level, `ispVacuum`
         * and `ispSea`, gives the size of the exit. A curve that says nothing
         * of the kind falls back to a usual size for the thrust.
         */
        public static PlumeNozzle Of(PlumeFamily family, double thrustKn, double share, double ispVacuum, double ispSea)
        {
            double thrust = thrustKn * share;
            if (family == PlumeFamily.None || !(thrust > 0) || double.IsInfinity(thrust)) return default;
            double area = thrust * (family == PlumeFamily.Jet ? JetArea : RocketArea);
            double lost = (ispVacuum - ispSea) / ispVacuum;
            if (family != PlumeFamily.Jet && ispVacuum > 0 && ispSea > 0 && lost > 0) area = Math.Max(thrust * lost / SeaLevelKPa, thrust * LeastArea);
            return new PlumeNozzle(family, Rim * Math.Sqrt(area / Math.PI), thrust / area);
        }

        /* The plume at `throttle` from 0 to 1 in air of `atm` atmospheres. False when the engine is as good as off. */
        public bool TryAt(double throttle, double atm, out PlumeShape shape)
        {
            shape = default;
            if (!Works || !(throttle >= PlumeShape.OffBelow)) return false;
            shape = new PlumeShape(this, Math.Min(1, throttle), atm > 0 ? atm : 0);
            return true;
        }
    }

    /*
     * An engine's plume at one throttle in one pressure of air: a string of
     * soft puffs along the nozzle's axis, close enough to run together. Drawn
     * from the engine's own particle effects (PlumeLit) where the game's are
     * known; otherwise in a plain look of its family, which in thick air is
     * short, narrow and bright and tapers to a point, and without air is
     * long, spreads and is faint. It does not move: a steady engine is a
     * steady flame. Unity-free.
     */
    internal readonly struct PlumeShape
    {
        public const int Puffs = 18;
        /* The record holds throttle to about 2%, so less than this is an engine that is off. */
        public const double OffBelow = 0.01;

        /* A puff's light falls off as (1 - x * x) squared, whose sum over its width is 16/15 of its half length. */
        internal const double Spread = 16.0 / 15.0;
        internal const double Overlap = 1.6;
        private const double Bunching = 1.6;
        /* A puff's soft edge reaches this far past the width it stands for. */
        internal const double Soft = 1.5;
        /* How much of a plain look's light is left looking straight along the axis. */
        private const double PlainEndOn = 0.2;

        /* Lengths in nozzle radii, and brightness, in sea level air and in none; how far it spreads in none; its colour near the nozzle and at the tail. */
        private readonly struct Look
        {
            public readonly double SeaLength, SpaceLength, SeaGlow, SpaceGlow, Widens;
            public readonly float R0, G0, B0, R1, G1, B1;

            public Look(double seaLength, double spaceLength, double seaGlow, double spaceGlow, double widens,
                float r0, float g0, float b0, float r1, float g1, float b1)
            {
                SeaLength = seaLength; SpaceLength = spaceLength; SeaGlow = seaGlow; SpaceGlow = spaceGlow; Widens = widens;
                R0 = r0; G0 = g0; B0 = b0; R1 = r1; G1 = g1; B1 = b1;
            }
        }

        /* In the order of PlumeFamily. */
        private static readonly Look[] s_looks =
        {
            default,
            new Look(22, 60, 1.0, 0.45, 5.0, 1f, 0.82f, 0.55f, 1f, 0.42f, 0.16f),
            new Look(20, 60, 0.7, 0.32, 5.0, 0.75f, 0.85f, 1f, 0.45f, 0.5f, 1f),
            new Look(28, 55, 1.1, 0.65, 3.5, 1f, 0.88f, 0.62f, 1f, 0.55f, 0.22f),
            new Look(12, 30, 0.35, 0.18, 4.0, 0.95f, 0.95f, 1f, 0.7f, 0.75f, 0.9f),
            new Look(20, 40, 0.75, 0.6, 1.5, 0.55f, 0.85f, 1f, 0.15f, 0.4f, 1f),
            new Look(16, 50, 0.5, 0.25, 5.0, 1f, 0.85f, 0.75f, 0.8f, 0.5f, 0.45f),
            new Look(9, 10, 0.4, 0.2, 0.5, 1f, 0.75f, 0.5f, 0.7f, 0.45f, 0.4f),
        };

        private readonly PlumeFamily _family;
        private readonly double _radius, _glow, _thin, _squeeze;
        private readonly PlumeLit _lit;
        public readonly double LengthM;

        /* A flame from the engine's own effects. */
        internal PlumeShape(PlumeLit lit)
        {
            this = default;
            _lit = lit;
            LengthM = lit.LengthM;
        }

        internal PlumeShape(in PlumeNozzle nozzle, double throttle, double atm)
        {
            _lit = null;
            _family = nozzle.Family;
            _radius = nozzle.RadiusM;
            var look = s_looks[(int)_family];
            /* 1 without air, falling fast in the first few percent of an atmosphere and slowly after. */
            _thin = 1 / (1 + 12 * atm);
            /* Air thicker than Kerbin's squeezes it further. */
            _squeeze = Math.Pow(1 + atm, -0.15);
            double push = Math.Max(0.7, Math.Min(1.4, Math.Pow(nozzle.Push / 500, 0.25)));
            LengthM = _radius * push * Mix(look.SeaLength, look.SpaceLength, _thin) * _squeeze * (0.4 + 0.6 * throttle);
            double lights = Math.Min(1, throttle / 0.1);
            _glow = Mix(look.SeaGlow, look.SpaceGlow, _thin) * (0.4 + 0.6 * throttle) * lights;
        }

        /*
         * What an engine of type `engineType` (EngineType's name) burning
         * `propellants` throws out. The propellants decide first, since mods
         * often leave the type alone. One that throws out nothing hot, a
         * propeller or an electric engine without a propellant, is None.
         */
        public static PlumeFamily FamilyOf(string engineType, IEnumerable<string> propellants)
        {
            if (propellants == null || engineType == "Piston") return PlumeFamily.None;
            bool air = false, other = false, solid = false, mono = false, noble = false, hydrogen = false;
            foreach (var name in propellants)
            {
                if (string.IsNullOrEmpty(name) || name == "ElectricCharge") continue;
                if (name == "IntakeAir" || name == "IntakeAtm")
                {
                    air = true;
                    continue;
                }
                other = true;
                solid |= name == "SolidFuel" || name == "HTPB" || name == "PBAN";
                mono |= name == "MonoPropellant" || name == "Hydrazine";
                noble |= name == "XenonGas" || name == "ArgonGas" || name == "KryptonGas";
                hydrogen |= name == "LqdHydrogen";
            }
            if (!other) return PlumeFamily.None;
            if (air) return PlumeFamily.Jet;
            if (solid) return PlumeFamily.Solid;
            if (noble || engineType == "Electric") return PlumeFamily.Ion;
            if (engineType == "Nuclear") return PlumeFamily.Nuclear;
            if (hydrogen) return PlumeFamily.Hydrogen;
            if (mono || engineType == "MonoProp") return PlumeFamily.Mono;
            return engineType == "SolidBooster" ? PlumeFamily.Solid : PlumeFamily.Liquid;
        }

        /* Half its width at `u` from 0 at the nozzle to 1 at the end. */
        public double RadiusAt(double u) =>
            _radius * (1 + (0.3 + s_looks[(int)_family].Widens * _thin) * Math.Pow(u, 0.7)) * (1 - Mix(0.75, 0.15, _thin) * Math.Pow(u, 1.5)) * _squeeze;

        /* Its brightness there: dimmer as the same light spreads wider. */
        public double GlowAt(double u) => u >= 1 ? 0 : _glow * Math.Pow(1 - u, 1.3) * Math.Pow(1 + (0.3 + s_looks[(int)_family].Widens * _thin) * u, -0.8);

        public double RedAt(double u)
        {
            var look = s_looks[(int)_family];
            return Mix(look.R0, look.R1, Math.Sqrt(u));
        }

        /* Where puff `i` starts and ends along the plume, from 0 at the nozzle to 1 at the end: closer together near the nozzle. */
        internal static void Span(int i, out double from, out double to)
        {
            from = Math.Pow((double)i / Puffs, Bunching);
            to = Math.Pow((i + 1.0) / Puffs, Bunching);
        }

        /*
         * How much of its light the plume keeps seen end on, for Seen. A flame
         * from the game's particles keeps all of it, since each particle is a
         * square turned to the lens that adds the same light from any side,
         * and so stacks up along the line of sight as the game's do.
         */
        public double EndOn => _lit != null ? 1 : PlainEndOn;

        public PlumePuff PuffAt(int i)
        {
            if (_lit != null) return _lit.PuffAt(i);
            var look = s_looks[(int)_family];
            Span(i, out double from, out double to);
            double u = 0.5 * (from + to), spacing = (to - from) * LengthM;
            double glow = GlowAt(u);
            double hue = Math.Sqrt(u);
            return new PlumePuff
            {
                Along = u * LengthM,
                HalfLength = Overlap * spacing,
                Radius = Soft * RadiusAt(u),
                Spacing = spacing,
                R = (float)(glow * Mix(look.R0, look.R1, hue)),
                G = (float)(glow * Mix(look.G0, look.G1, hue)),
                B = (float)(glow * Mix(look.B0, look.B1, hue)),
            };
        }

        /* How far from the nozzle any corner of its puffs can reach, seen from any side. */
        public double ReachM()
        {
            double reach = 0;
            for (int i = 0; i < Puffs; i++)
            {
                var puff = PuffAt(i);
                double r = Math.Abs(puff.Along) + puff.HalfLength + 2 * puff.Radius;
                if (r > reach) reach = r;
            }
            return reach;
        }

        /*
         * How a puff looks from a line of sight at an angle of sine `sin` to
         * the axis: its half length across the view, and what its light is
         * multiplied by so that the puffs overlapping there add up to the
         * plume's own brightness from the side. Turned towards the axis, a
         * puff keeps `endOn` of its light (EndOn).
         */
        public static void Seen(in PlumePuff puff, double sin, double endOn, out double half, out double gain)
        {
            double along = puff.HalfLength * sin;
            half = Math.Sqrt(along * along + puff.Radius * puff.Radius * Math.Max(0, 1 - sin * sin));
            gain = puff.Spacing * Math.Max(sin, endOn) / (Spread * half);
        }

        /* Fades a puff of `radius` out as the lens, `distance` from it, comes inside. */
        public static double NearFade(double distance, double radius)
        {
            double x = Math.Max(0, Math.Min(1, distance / radius - 0.5));
            return x * x * (3 - 2 * x);
        }

        private static double Mix(double a, double b, double t) => a + (b - a) * t;
    }
}
