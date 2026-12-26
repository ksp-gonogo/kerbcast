using System;
using System.Collections.Generic;
using System.Diagnostics;
using Kerbcast;

/*
 * How much game time the craft history holds for a large save: 50 craft of 20
 * to 300 parts, 160 on average. Four are under way and loaded: a launch
 * ascending at 1.5 to 3 g with a gimballed attitude, a lander on a powered
 * descent, a plane turning, and a rover driving over rough ground. Eleven
 * stand on a surface and 35 coast. The four are never idle, which no real
 * game keeps up, so the reach is the worst this mix gives.
 *
 * "Before" records neither part states, engines nor aims and uses the old
 * tolerance for a craft on a surface (1 m), by leaving out the samples it
 * would have left out.
 */
const long Cap = LightHistory.DefaultMemoryCapBytes;
const int SaveCapBytes = 4 * 1024 * 1024 / 4 * 3;
const int Craft = 50;
const double Dt = 0.02, MuKerbin = 3.5316e12, R = 600000;
var spin = new DVec3(0, 0, 2.9e-4);
var bodies = new[]
{
    new HistoryBody { Index = 0, Parent = -1, Mu = 1.1723328e18, Radius = 2.616e8, SoiRadius = double.PositiveInfinity },
    new HistoryBody { Index = 1, Parent = 0, Mu = MuKerbin, Radius = R, SoiRadius = 84159286, MaxOrbitalSpeed = 9285, PeriapsisM = 1.36e10 },
};
int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

int PartsOf(uint pid) => 20 + (int)(pid * 137 % 281);

LightHistory Run(double seconds, bool full, out double perTickUs, out long statesBytes)
{
    /* A horizon of 2 h 13 min, so that only the caps limit the reach. */
    var h = new LightHistory { SystemDiameterM = 2.4e11, MemoryCapBytes = Cap };
    h.SetBodies(bodies);
    h.SetLightSpeed(3e7);
    double t0 = 1e8, vc = Math.Sqrt(MuKerbin / 700000);
    for (uint pid = 1; pid <= Craft; pid++)
    {
        int n = PartsOf(pid);
        var parts = new PartRecord[n];
        for (int i = 0; i < n; i++) parts[i] = new PartRecord { Pid = pid * 1000 + (uint)i, Name = "part" + i % 60, Px = i * 0.1f, Qw = 1, RadiusM = 1.5f };
        bool ground = pid > 4 && pid <= 15 || pid == 4;
        h.Record(pid, new HistoryState
        {
            Ut = t0, Body = 1, Kind = ground ? HistoryKind.Surface : HistoryKind.Conic, Position = new DVec3(ground ? R : 700000 + pid * 1000, 0, 0),
            Velocity = ground ? DVec3.Cross(spin, new DVec3(R, 0, 0)) : new DVec3(0, vc, 0), Attitude = DQuat.Identity, AngularVelocity = ground ? spin : default,
        }, HistoryReason.Start);
        h.SetComposition(pid, t0, parts, 0, 0, 0);
        /* One part in six deploys, one in five has variants. */
        if (!full) continue;
        for (int i = 0; i < n; i++)
        {
            if (i % 6 == 0) h.ObservePartState(pid, pid * 1000 + (uint)i, 0, StateChannel.Look, i % 12 == 0 ? 1 : 0, true, t0);
            if (i % 5 == 0) h.ObservePartState(pid, pid * 1000 + (uint)i, 1, StateChannel.Look, i % 3, true, t0);
        }
    }

    var rng = new Random(1);
    var cams = new object[6];
    for (int i = 0; i < cams.Length; i++) cams[i] = new object();
    double bump = 0, com = 0;
    DVec3 rover = default;
    bool haveRover = false;
    long ticks = (long)(seconds / Dt);
    var sw = new Stopwatch();
    long timed = 0;
    for (long k = 1; k <= ticks; k++)
    {
        double s = k * Dt, ut = t0 + s;
        sw.Start();
        for (uint pid = 1; pid <= 3; pid++)
        {
            /* Flight as a circle about a point, whose pull no conic follows: 1.5 to 3 g, with the attitude always turning. */
            double g = 9.8 * (pid == 1 ? 1.5 + 1.5 * (s % 180 / 180) : pid == 2 ? 1.6 : 2.0);
            double speed = pid == 1 ? 900 : pid == 2 ? 120 : 220, w = g / speed, rad = speed / w;
            double a = w * s;
            var at = new DVec3(R + 20000 + rad * Math.Cos(a), rad * Math.Sin(a), pid * 1000);
            var v = new DVec3(-speed * Math.Sin(a), speed * Math.Cos(a), 0);
            h.Sample(pid, new HistoryState
            {
                Ut = ut, Body = 1, Kind = HistoryKind.Conic, Position = at, Velocity = v,
                Attitude = DQuat.FromRotationVector(new DVec3(0.02 * Math.Sin(s * 1.3), 0, a)), AngularVelocity = new DVec3(0, 0, w),
            }, true, true);
        }

        /* A rover at 8 m/s, stopping for 20 s in every 60. */
        bump += ((s % 60 < 40 ? rng.NextDouble() * 0.1 : 0.05) - bump) * 0.2;
        double along = Math.Floor(s / 60) * 320 + Math.Min(s % 60, 40) * 8;
        var place = DQuat.FromRotationVector(spin * s).Rotate(DQuat.FromRotationVector(new DVec3(0, 0, along / R)).Rotate(new DVec3(R + bump, 0, 0)));
        bool take = true;
        if (!full)
        {
            /* The old gate: nothing until 1 m from the last entry. */
            var carried = haveRover ? DQuat.FromRotationVector(spin * (s - rover.Z)).Rotate(new DVec3(rover.X, rover.Y, 0)) : default;
            take = !haveRover || (carried - new DVec3(place.X, place.Y, 0)).Magnitude > 1;
        }
        if (take)
        {
            long before = h.EntriesWritten;
            h.Sample(4, new HistoryState
            {
                Ut = ut, Body = 1, Kind = HistoryKind.Surface, Position = place, Velocity = DVec3.Cross(spin, place),
                Attitude = DQuat.FromRotationVector(spin * s), AngularVelocity = spin,
            }, true, false);
            if (h.EntriesWritten != before) { rover = new DVec3(place.X, place.Y, s); haveRover = true; }
        }

        /* The launch drains 12 m of centre of mass in every 180 s. */
        com = s % 180 / 180 * 12;
        h.MoveCom(1, ut, 0, (float)com, 0);

        if (full && k % 12 == 0)
        {
            /* Four times a second, as the game is looked at: 9 engines on the launch, 3 on the lander, 2 on the plane, throttles always moving. */
            for (uint pid = 1; pid <= 3; pid++)
            {
                int engines = pid == 1 ? 9 : pid == 2 ? 3 : 2;
                float throttle = (float)(0.6 + 0.4 * Math.Sin(s * (pid == 2 ? 0.8 : 0.1)));
                for (uint e = 0; e < engines; e++)
                {
                    h.ObservePartState(pid, pid * 1000 + e, 2, StateChannel.EnginePower, throttle, false, ut);
                    h.ObservePartState(pid, pid * 1000 + e, 2, StateChannel.EngineState, 1, true, ut);
                }
                /* Gear or panels cycled every 2 min. */
                for (uint i = 0; i < 6; i++)
                    h.ObservePartState(pid, pid * 1000 + i * 6, 0, StateChannel.Look, (float)Math.Min(1, s % 240 < 120 ? s % 120 / 5 : 1 - Math.Min(1, s % 120 / 5)), false, ut);
            }
        }
        if (full)
            for (uint c = 0; c < cams.Length; c++) h.Aims.Observe(9000 + c, cams[c], ut, (float)(40 * Math.Sin(s / (20 + c * 5))), 5, 40);
        sw.Stop();
        timed++;
        if (k % 250 == 0) h.Trim(ut);
    }
    perTickUs = sw.Elapsed.TotalMilliseconds * 1000 / timed;
    statesBytes = 0;
    foreach (var t in h.Tracks) if (t.States != null) statesBytes += t.States.Bytes;
    return h;
}

double[] targets = { 20, 30, 50 };
double[] reach = new double[2], saveReach = new double[2];
foreach (bool full in new[] { false, true })
{
    string name = full ? "after " : "before";
    /* Long enough to hit the cap: the span the ring then holds is its reach. */
    const double Hour = 3600;
    var h = Run(2 * Hour, full, out double us, out long states);
    double held = h.LatestUt - (double.IsNegativeInfinity(h.FloorUt) ? 1e8 : Math.Max(h.FloorUt, 1e8));
    long fixedBytes = Run(1, full, out _, out _).Bytes;
    double rate = (h.Bytes - fixedBytes) / held;
    double capS = (Cap - fixedBytes) / rate;
    reach[full ? 1 : 0] = capS;
    Console.WriteLine($"{name} 2 h flown: {h.Bytes / 1048576.0:F1} MiB held for {held / 60:F0} min, {fixedBytes / 1048576.0:F2} MiB of it the craft at rest; "
        + $"{rate:F0} bytes a game second, so the 64 MiB cap is reached after {capS / 60:F0} min");
    if (full) Console.WriteLine($"       part states {states / 1048576.0:F2} MiB, aims {h.Aims.CornerCount * 20 / 1024.0:F0} KiB beside the cap in {h.Aims.CameraCount} cameras; {us:F1} us a tick for the four craft and six cameras");
    foreach (double t in targets) Check(capS >= t * 60, $"{name} {t} min fits in memory ({(fixedBytes + rate * t * 60) / 1048576:F1} MiB)");

    var data = h.Save(h.LatestUt, SaveCapBytes, out double floor, out int dropped);
    saveReach[full ? 1 : 0] = h.LatestUt - floor;
    var back = new LightHistory { SystemDiameterM = 2.4e11 };
    back.SetBodies(bodies);
    bool ok = back.Load(data, h.LatestUt, out string error);
    Console.WriteLine($"{name} the 4 MiB in a save keeps the last {(h.LatestUt - floor) / 60:F0} min ({data.Length / 1024} KiB, {dropped} craft left out)");
    Check(ok && back.LoadNote == null && back.TrackCount == h.TrackCount, $"{name} that save loads back whole ({error})");
}
Check(reach[1] > reach[0] * 0.5, $"the additions keep {100 * reach[1] / reach[0]:F0}% of the reach in memory and {100 * saveReach[1] / saveReach[0]:F0}% in a save");
Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
