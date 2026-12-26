using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* What a part's module is recorded for. The numbers are written into saves. */
    internal enum StateChannel : byte
    {
        /* A deploying module's position from 0 to 1 along its animation or PartStateHistory.Broken, a variant's index, or a ChuteLook. */
        Look = 0,
        /* An engine's throttle as it runs, from 0 to 1. */
        EnginePower = 1,
        /* An engine's EngineFlags. */
        EngineState = 2,
        /* How far an open parachute leans from the others of its symmetry group at most, in degrees (ChuteLook.MostSpread). */
        ChuteSpread = 3,
        /* Where a wheel's or leg's suspension holds its moving part, in that part's parent's axes, one channel per axis. */
        SuspensionX = 4,
        SuspensionY = 5,
        SuspensionZ = 6,
        /* How far a launch clamp's tower reaches down to the ground, in metres (LaunchClamp.height). */
        ClampHeight = 7,
        /* How a launch clamp's tower is turned to stand upright: the x, y and z of its rotation, whose w is never negative (ClampLook). */
        ClampTurnX = 8,
        ClampTurnY = 9,
        ClampTurnZ = 10,
        /* How far a part's skin heat has gone along the game's glow, from 0 for none to 1 at its hottest (PartHeat), under module 0. */
        SkinHeat = 11,
        /* How hot a part runs against what it can take, from 0 to 1, while the game rims it as overheating, and 0 while it does not (HeatEdge), under module 0. */
        HeatEdge = 12,
        /* A lamp's colour, one channel each from 0 to 1 (ModuleLight.lightR, lightG and lightB); its Look is on or off (LightLook). */
        LightR = 13,
        LightG = 14,
        LightB = 15,
        /* How far a player turned a lamp's head about its two axes, in degrees (ModuleLight.rotationAngle and pitchAngle). */
        LightTurn = 16,
        LightPitch = 17,
        /* Where a robotic part's moving half or a control surface stands in its parent's axes, one channel per axis. */
        MovingX = 18,
        MovingY = 19,
        MovingZ = 20,
        /* How it is turned in its parent's axes: the x, y and z of its rotation, whose w is never negative (ClampLook.Recorded). */
        MovingTurnX = 21,
        MovingTurnY = 22,
        MovingTurnZ = 23,
        /* A procedural fairing's sides and its number of cross sections; its Look is whether the shell stands (FairingLook). */
        FairingSides = 24,
        FairingSections = 25,
        /* The first of FairingLook.MaxSections pairs, each a section's height then its radius, in metres (FairingLook.Height and Radius). */
        FairingShape = 26,
        /* How the pivot of a panel or radiator that follows the Sun is turned in its parent's axes, as the game turned it: the x, y and z of its rotation, whose w is never negative (ClampLook.Recorded). */
        PanelTurnX = 27,
        PanelTurnY = 28,
        PanelTurnZ = 29,
    }

    [System.Flags]
    internal enum EngineFlags : byte
    {
        None = 0,
        Ignited = 1,
        Flameout = 2,
    }

    /*
     * How one craft's parts looked and which engines ran over time, by the
     * part's id, the module's place on the part and what is recorded of it.
     * Only changes add anything.
     */
    internal sealed class PartStateHistory
    {
        /* The position of a deploying part that has broken off. */
        public const float Broken = 2f;
        /* Positions closer than this are the same one. */
        public const float Tolerance = 0.002f;
        public const float PowerTolerance = 0.02f;
        /* Metres: a wheel's suspension works all the time it rolls, and a centimetre is not seen. */
        public const float PlaceTolerance = 0.01f;

        /* Accounting sizes: a line with its two arrays and its place in the dictionary, and one corner. */
        public const int LineBytes = 224;
        public const int CornerBytes = 12;

        internal readonly Dictionary<ulong, MotionLine> Lines = new Dictionary<ulong, MotionLine>();
        /* The parts with a skin heat or an overheating rim recorded, so a stand-in of a craft that never glowed looks for none. */
        internal readonly HashSet<uint> HeatParts = new HashSet<uint>();
        private readonly List<ulong> _scratch = new List<ulong>();

        /* Moves on whenever a read may give something else than before. */
        public int Version { get; private set; }

        public static ulong KeyOf(uint part, byte module, StateChannel channel) => ((ulong)part << 16) | ((ulong)channel << 8) | module;
        public static uint PartOf(ulong key) => (uint)(key >> 16);
        public static StateChannel ChannelOf(ulong key) => (StateChannel)(byte)(key >> 8);
        public static byte ModuleOf(ulong key) => (byte)key;

        public long Bytes
        {
            get
            {
                long b = 0;
                foreach (var line in Lines.Values) b += CostOf(line);
                return b;
            }
        }

        private static long CostOf(MotionLine line) => LineBytes + (long)line.Capacity * CornerBytes;

        /* A module's state at `ut`; `jump` for one that changes at once rather than moving there. Returns the bytes added. */
        public long Observe(uint part, byte module, StateChannel channel, float value, bool jump, double ut)
        {
            ulong key = KeyOf(part, module, channel);
            long before = 0;
            if (Lines.TryGetValue(key, out var line)) before = CostOf(line);
            else
            {
                Lines[key] = line = new MotionLine(1);
                if (IsHeat(channel)) HeatParts.Add(part);
            }
            /* Outside 0 to 1 a look or a spread is a state of its own, not a place along the way; a suspension's place or a tower's height is any length. */
            if (line.Count > 0 && !IsPlace(channel) && (Apart(value) || Apart(line.ValueAt(line.Count - 1, 0)))) jump = true;
            /* A pivot turning past half a turn flips its recorded rotation's sign, and in between it would sweep back the other way. */
            if (line.Count > 0 && IsPanelTurn(channel) && Math.Abs(value - line.ValueAt(line.Count - 1, 0)) > 1) jump = true;
            bool changed = jump ? line.Jump(ut, value, 0, 0) : line.Push(ut, value, 0, 0, ToleranceOf(channel), 0, 0);
            if (changed) Version++;
            return CostOf(line) - before;
        }

        /* A line read back from a save. */
        public void Restore(ulong key, MotionLine line)
        {
            Lines.Add(key, line);
            if (IsHeat(ChannelOf(key))) HeatParts.Add(PartOf(key));
            Version++;
        }

        private void Removed(ulong key)
        {
            Lines.Remove(key);
            uint part = PartOf(key);
            if (IsHeat(ChannelOf(key)) && !Lines.ContainsKey(KeyOf(part, 0, StateChannel.SkinHeat)) && !Lines.ContainsKey(KeyOf(part, 0, StateChannel.HeatEdge)))
                HeatParts.Remove(part);
        }

        private static bool IsHeat(StateChannel channel) => channel == StateChannel.SkinHeat || channel == StateChannel.HeatEdge;

        private static bool Apart(float value) => value > 1 || value < 0;

        private static bool IsPlace(StateChannel channel) =>
            (channel >= StateChannel.SuspensionX && channel <= StateChannel.SuspensionZ) || channel == StateChannel.ClampHeight
            || channel == StateChannel.LightTurn || channel == StateChannel.LightPitch
            || (channel >= StateChannel.MovingX && channel <= StateChannel.MovingTurnZ) || IsPanelTurn(channel);

        /* A rotation's parts are no lengths: a hundredth of one would be a degree. */
        private static bool IsTurn(StateChannel channel) => (channel >= StateChannel.MovingTurnX && channel <= StateChannel.MovingTurnZ) || IsPanelTurn(channel);

        private static bool IsPanelTurn(StateChannel channel) => channel >= StateChannel.PanelTurnX && channel <= StateChannel.PanelTurnZ;

        private static float ToleranceOf(StateChannel channel) =>
            channel == StateChannel.EnginePower ? PowerTolerance : IsTurn(channel) ? Tolerance : IsPlace(channel) ? PlaceTolerance : Tolerance;

        /* Whether a module's state was recorded at or before `ut`, rather than read back from the first record. */
        public bool RecordedBy(uint part, byte module, StateChannel channel, double ut) =>
            Lines.TryGetValue(KeyOf(part, module, channel), out var line) && line.Count > 0 && ut >= line.FirstUt;

        /*
         * A module's state at `ut`, narrowing `from` and `until` to the
         * stretch over which it stays so. Before the first record it is the
         * first one, the nearest thing known. False for a module never recorded.
         */
        public bool TryRead(uint part, byte module, StateChannel channel, double ut, out float value, ref double from, ref double until)
        {
            value = 0;
            if (!Lines.TryGetValue(KeyOf(part, module, channel), out var line) || line.Count == 0) return false;
            if (!line.TryRead(ut, out value, out _, out _, out double a, out double b))
            {
                value = line.ValueAt(0, 0);
                b = line.FirstUt;
            }
            if (a > from) from = a;
            if (b < until) until = b;
            return true;
        }

        public void Trim(double floor)
        {
            foreach (var line in Lines.Values) line.Trim(floor);
        }

        /* Forgets parts the craft no longer has in any record, unless they were seen since `floor`. */
        public void Forget(HashSet<uint> parts, double floor)
        {
            _scratch.Clear();
            foreach (var kv in Lines)
                if (kv.Value.LastUt < floor && !parts.Contains(PartOf(kv.Key))) _scratch.Add(kv.Key);
            foreach (var key in _scratch) Removed(key);
        }

        public void Rewind(double ut)
        {
            Version++;
            _scratch.Clear();
            foreach (var kv in Lines)
            {
                kv.Value.Rewind(ut);
                if (kv.Value.Count == 0) _scratch.Add(kv.Key);
            }
            foreach (var key in _scratch) Removed(key);
        }
    }

    /*
     * A part's glow with heat as the game draws it
     * (PhysicsGlobals.GetBlackBodyRadiation): its skin temperature's place
     * between where the glow starts and where it is brightest. Nothing below
     * the start, so a craft that stays cool records nothing.
     */
    internal static class PartHeat
    {
        public static float Of(double skinK, float fromK, float toK)
        {
            if (!(skinK > fromK) || !(toK > fromK) || double.IsInfinity(skinK)) return 0f;
            return (float)Math.Min(1.0, (skinK - fromK) / (toK - fromK));
        }
    }

    /*
     * The rim the game puts on a part of the craft in control as it nears
     * its heat limit, when its temperature gauges are set to rim parts
     * (TemperatureGauge.GaugeUpdate): the hotter of skin and inside against
     * their limits, shown above `threshold`, red at the threshold and orange
     * at the limit, brighter as it heats.
     */
    internal static class HeatEdge
    {
        /* The gauge's reading while the rim shows, else 0. */
        public static float Of(double skinK, double skinMaxK, double insideK, double maxK, float threshold)
        {
            float reading = (float)(skinK / skinMaxK);
            float inside = (float)(insideK / maxK);
            if (inside > reading) reading = inside;
            if (reading < 0f) reading = 0f;
            else if (reading > 1f) reading = 1f;
            return reading > threshold && reading > 0f ? reading : 0f;
        }

        /*
         * The rim's colour for a reading, as Part.Highlight hands it to the
         * part shader's _RimColor, with `limit` the game's highlight
         * brightness (Highlighter.HighlighterLimit). Clear for no reading.
         */
        public static void Rim(float reading, float threshold, float limit, out float r, out float g, out float b, out float a)
        {
            r = g = b = a = 0f;
            if (!(reading > 0f)) return;
            float along = threshold != 1f ? (reading - threshold) / (1f - threshold) : 0f;
            if (along < 0f) along = 0f;
            else if (along > 1f) along = 1f;
            float scale = reading > 1f ? 1f : reading;
            /* XKCDColors.Red and XKCDColors.KSPNotSoGoodOrange. */
            r = (0.8980392f + (1f - 0.8980392f) * along) * scale;
            g = 0.694f * along * scale;
            a = scale * limit;
        }
    }
}
