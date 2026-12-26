using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}
bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;

const int Sun = 0, Kerbin = 1, Mun = 2;
const double MuSun = 1.1723328e18, MuKerbin = 3.5316e12, MuMun = 6.5138398e10;
var bodies = new[]
{
    new HistoryBody { Index = Sun, Parent = -1, Mu = MuSun, Radius = 2.616e8, SoiRadius = double.PositiveInfinity },
    new HistoryBody { Index = Kerbin, Parent = Sun, Mu = MuKerbin, Radius = 600000, SoiRadius = 84159286, MaxOrbitalSpeed = 9285,
        PeriapsisM = 1.36e10 },
    new HistoryBody { Index = Mun, Parent = Kerbin, Mu = MuMun, Radius = 200000, SoiRadius = 2429559, MaxOrbitalSpeed = 543, PeriapsisM = 1.2e7 },
};
double[] mus = { MuSun, MuKerbin, MuMun };

LightHistory NewRing()
{
    var h = new LightHistory { SystemDiameterM = 2.4e11 };
    h.SetBodies(bodies);
    h.SetLightSpeed(299792458.0);
    return h;
}

HistoryState State(double ut, int body, DVec3 r, DVec3 v, DQuat q = default, DVec3 w = default) => new HistoryState
{
    Ut = ut, Body = body, Kind = HistoryKind.Conic, Position = r, Velocity = v,
    Attitude = q.W == 0 && q.X == 0 && q.Y == 0 && q.Z == 0 ? DQuat.Identity : q, AngularVelocity = w,
};

/* RK4 under the body's gravity plus a thrust acceleration along the velocity,
   the way the game's physics moves a loaded craft. */
void Step(ref DVec3 r, ref DVec3 v, double mu, double thrust, double dt)
{
    DVec3 Acc(DVec3 p, DVec3 u)
    {
        double m = p.Magnitude;
        var g = p * (-mu / (m * m * m));
        return thrust != 0 ? g + u.Normalized * thrust : g;
    }
    var k1v = Acc(r, v); var k1r = v;
    var k2v = Acc(r + k1r * (dt / 2), v + k1v * (dt / 2)); var k2r = v + k1v * (dt / 2);
    var k3v = Acc(r + k2r * (dt / 2), v + k2v * (dt / 2)); var k3r = v + k2v * (dt / 2);
    var k4v = Acc(r + k3r * dt, v + k3v * dt); var k4r = v + k3v * dt;
    r = r + (k1r + k2r * 2 + k3r * 2 + k4r) * (dt / 6);
    v = v + (k1v + k2v * 2 + k3v * 2 + k4v) * (dt / 6);
}

/* ---- Kepler reads ---- */
{
    double r0 = 700000, vc = Math.Sqrt(MuKerbin / r0), period = 2 * Math.PI * Math.Sqrt(r0 * r0 * r0 / MuKerbin);
    LightHistoryMath.Kepler(new DVec3(r0, 0, 0), new DVec3(0, vc, 0), MuKerbin, period / 4, out var r, out var v);
    Check(Near(r.X, 0, 1e-3) && Near(r.Y, r0, 1e-3) && Near(v.X, -vc, 1e-6), "a circular orbit turns a quarter in a quarter period");

    /* Against an independent mean-anomaly solve. */
    double e = 0.5, rp = 700000, a = rp / (1 - e), n = Math.Sqrt(MuKerbin / (a * a * a));
    double vp = Math.Sqrt(MuKerbin * (1 + e) / rp);
    double worst = 0;
    foreach (double t in new[] { 100.0, 1234.5, 5000, 100.3 * 2 * Math.PI / n, -777 })
    {
        double M = n * t, E = M;
        for (int i = 0; i < 50; i++) E -= (E - e * Math.Sin(E) - M) / (1 - e * Math.Cos(E));
        var expect = new DVec3(a * (Math.Cos(E) - e), a * Math.Sqrt(1 - e * e) * Math.Sin(E), 0);
        LightHistoryMath.Kepler(new DVec3(rp, 0, 0), new DVec3(0, vp, 0), MuKerbin, t, out r, out _);
        worst = Math.Max(worst, (r - expect).Magnitude);
    }
    Check(worst < 1e-3, $"an eccentric orbit matches Kepler's equation, forward, backward and after 100 periods (worst {worst:E1} m)");

    double eh = 1.5, ah = rp / (eh - 1), nh = Math.Sqrt(MuKerbin / (ah * ah * ah));
    double vph = Math.Sqrt(MuKerbin * (1 + eh) / rp);
    worst = 0;
    foreach (double t in new[] { 60.0, 3000, 40000, -2500 })
    {
        double M = nh * t, H = Math.Asinh(M / eh);
        for (int i = 0; i < 100; i++) H -= (eh * Math.Sinh(H) - H - M) / (eh * Math.Cosh(H) - 1);
        var expect = new DVec3(ah * (eh - Math.Cosh(H)), ah * Math.Sqrt(eh * eh - 1) * Math.Sinh(H), 0);
        LightHistoryMath.Kepler(new DVec3(rp, 0, 0), new DVec3(0, vph, 0), MuKerbin, t, out r, out _);
        worst = Math.Max(worst, (r - expect).Magnitude / expect.Magnitude);
    }
    Check(worst < 1e-9, $"a hyperbola matches the hyperbolic Kepler equation (worst relative {worst:E1})");

    LightHistoryMath.Kepler(new DVec3(rp, 0, 0), new DVec3(0, vp, 0), MuKerbin, 4321, out r, out v);
    LightHistoryMath.Kepler(r, v, MuKerbin, -4321, out var back, out _);
    Check((back - new DVec3(rp, 0, 0)).Magnitude < 1e-3, "propagating forward then back returns to the start");
}

/* ---- Hermite and rotations ---- */
{
    DVec3 P(double t) => new DVec3(1 + 2 * t + 3 * t * t + 4 * t * t * t, -t * t * t, 5);
    DVec3 V(double t) => new DVec3(2 + 6 * t + 12 * t * t, -3 * t * t, 0);
    LightHistoryMath.Hermite(P(0), V(0), P(2), V(2), 2, 0.7, out var p, out var v);
    Check((p - P(0.7)).Magnitude < 1e-9 && (v - V(0.7)).Magnitude < 1e-9, "Hermite is exact for a cubic path");

    var w = new DVec3(0, 0, 0.3);
    var turned = DQuat.FromRotationVector(w * 1e-6).Rotate(new DVec3(1, 0, 0));
    var expect = new DVec3(1, 0, 0) + DVec3.Cross(w, new DVec3(1, 0, 0)) * 1e-6;
    Check((turned - expect).Magnitude < 1e-12, "a rotation vector moves a point at w x p, as KSP's surface velocity does");
    var q0 = DQuat.FromRotationVector(new DVec3(0.3, -0.2, 0.9));
    var q1 = DQuat.FromRotationVector(new DVec3(0.01, 0.02, -0.03)) * q0;
    var rv = DQuat.RotationVector(q0, q1);
    Check((rv - new DVec3(0.01, 0.02, -0.03)).Magnitude < 1e-12, "the rotation vector between two attitudes is recovered");
}

/* ---- The entry is 96 bytes ---- */
Check(Unsafe.SizeOf<HistoryEntry>() == LightHistory.EntryBytes, $"an entry is {Unsafe.SizeOf<HistoryEntry>()} bytes, as accounted");
Check(Unsafe.SizeOf<PartRecord>() <= LightHistory.PartBytes, $"a part record is {Unsafe.SizeOf<PartRecord>()} bytes, within its accounting");

/* ---- Coasting and burning craft: entries, bytes and read accuracy ---- */
const double Tick = 0.02;
(long entries, long bytes, double worstErr, double rate) Fly(double coast1, double burn, double coast2, double thrust, bool spin)
{
    var h = NewRing();
    double r0 = 700000;
    var r = new DVec3(r0, 0, 0);
    var v = new DVec3(0, Math.Sqrt(MuKerbin / r0), 0);
    var w = spin ? new DVec3(0.02, 0, 0.05) : new DVec3(0, 0, 0);
    var truth = new List<(double ut, DVec3 r)>();
    double ut = 1000, end = ut + coast1 + burn + coast2;
    var q = DQuat.Identity;
    long maxIn1s = 0;
    var recent = new Queue<double>();
    while (ut <= end)
    {
        if (h.Sample(1, State(ut, Kerbin, r, v, q, w), gated: true, checkAttitude: true))
        {
            recent.Enqueue(ut);
            while (recent.Peek() < ut - 1) recent.Dequeue();
            maxIn1s = Math.Max(maxIn1s, recent.Count);
        }
        truth.Add((ut, r));
        double tRel = ut - 1000;
        double a = tRel >= coast1 && tRel < coast1 + burn ? thrust : 0;
        Step(ref r, ref v, MuKerbin, a, Tick);
        q = (DQuat.FromRotationVector(w * Tick) * q).Normalized;
        ut += Tick;
    }
    double worst = 0;
    foreach (var (tu, tr) in truth)
    {
        if (!h.TryStateAt(1, tu, out var s)) { worst = double.PositiveInfinity; break; }
        worst = Math.Max(worst, (s.Position - tr).Magnitude);
    }
    return (h.EntryTotal, h.Bytes, worst, maxIn1s);
}

var coast = Fly(3600, 0, 0, 0, spin: true);
Console.WriteLine($"     coasting, spinning loaded craft, 1 h: {coast.entries} entries, {coast.bytes} bytes, read error {coast.worstErr:F3} m");
Check(coast.entries <= 3, "a coasting craft adds next to nothing in an hour");
Check(coast.worstErr <= 1.0, "a coasting craft reads back within the 1 m tolerance");

var burnRun = Fly(120, 60, 120, 10, spin: false);
Console.WriteLine($"     coast 2 min, burn 60 s at 1 g, coast 2 min: {burnRun.entries} entries, {burnRun.bytes} bytes "
    + $"(about {burnRun.bytes / 60.0 / 1024:F2} KB per burning second), read error {burnRun.worstErr:F3} m");
Check(burnRun.worstErr <= 1.0, "a burn reads back within the 1 m tolerance by Hermite between entries");
Check(burnRun.rate <= 11, $"gated entries stay at about 10 Hz or less (peak {burnRun.rate} in a second)");

var hard = Fly(10, 30, 10, 200, spin: false);
Console.WriteLine($"     20 g burn: {hard.entries} entries, read error {hard.worstErr:F3} m, peak {hard.rate} a second");
Check(hard.rate <= 11, "a violent burn is still capped at 10 Hz");

/* ---- The gate, piece by piece ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    h.Sample(7, State(0, Kerbin, r, v), gated: false, checkAttitude: false);
    h.Sample(7, State(10, Kerbin, r * 2, v), gated: false, checkAttitude: false);
    Check(h.Track(7).EntryCount == 1, "a craft on rails adds nothing on its own between events");
    h.Sample(7, State(10.01, Mun, new DVec3(2e6, 0, 0), v), gated: false, checkAttitude: false);
    Check(h.Track(7).EntryCount == 3 && h.Track(7).Last.Reason == HistoryReason.SoiChange, "a change of body always adds an entry, even on rails and inside the rate cap, after the old body's closing one");
    Check(h.TryStateAt(7, 5, out var before) && before.Body == Kerbin, "before the SOI change the craft reads about Kerbin");
    Check(h.TryStateAt(7, 20, out var after) && after.Body == Mun, "after it, about the Mun");
    h.Record(7, State(30, Mun, new DVec3(2e6, 0, 0), v), HistoryReason.Load);
    Check(h.Track(7).Last.Reason == HistoryReason.Load, "load and unload add entries through Record");

    var g = NewRing();
    LightHistoryMath.Kepler(r, v, MuKerbin, 0.5, out var rp, out var vp);
    g.Sample(8, State(0, Kerbin, r, v), true, true);
    g.Sample(8, State(0.5, Kerbin, rp + new DVec3(0, 0, 0.9), vp), true, true);
    Check(g.Track(8).EntryCount == 1, "0.9 m off the prediction is inside the tolerance");
    g.Sample(8, State(0.52, Kerbin, rp + new DVec3(0, 0, 1.1), vp), true, true);
    Check(g.Track(8).EntryCount == 2, "1.1 m off adds an entry");
    LightHistoryMath.Kepler(r, v, MuKerbin, 1.0, out var r2, out var v2);
    var tilted = DQuat.FromRotationVector(new DVec3(0, 0.15 * Math.PI / 180, 0));
    var a = NewRing();
    a.Sample(9, State(0, Kerbin, r, v), true, true);
    a.Sample(9, State(1, Kerbin, r2, v2, tilted), true, true);
    Check(a.Track(9).EntryCount == 2, "turning 0.15 degrees off the predicted attitude adds an entry");
    var b = NewRing();
    b.Sample(9, State(0, Kerbin, r, v), true, false);
    b.Sample(9, State(1, Kerbin, r2, v2, tilted), true, false);
    Check(b.Track(9).EntryCount == 1, "a craft on rails is gated on position only");
    var c = NewRing();
    c.Sample(9, State(0, Kerbin, r, v), true, true);
    c.Sample(9, State(0.05, Kerbin, r + new DVec3(0, 0, 50), v), true, true);
    Check(c.Track(9).EntryCount == 1, "nothing is added within 0.1 s of the last entry");
}

/* ---- A landed craft turns with its body and adds nothing while parked ---- */
{
    var h = NewRing();
    var spin = new DVec3(0, 0, 2 * Math.PI / 21549.425);
    var p0 = new DVec3(600000, 0, 0);
    var q0 = DQuat.Identity;
    long added = 0;
    for (double t = 0; t < 600; t += Tick)
    {
        var turn = DQuat.FromRotationVector(spin * t);
        var p = turn.Rotate(p0);
        var s = new HistoryState { Ut = t, Body = Kerbin, Kind = HistoryKind.Surface, Position = p, Velocity = DVec3.Cross(spin, p), Attitude = turn * q0, AngularVelocity = spin };
        if (h.Sample(3, s, true, true)) added++;
    }
    Check(added == 1, $"a parked landed craft adds only its first entry in ten minutes ({added})");
    var expect = DQuat.FromRotationVector(spin * 300).Rotate(p0);
    Check(h.TryStateAt(3, 300, out var mid) && (mid.Position - expect).Magnitude < 0.01, "and reads back on the turning surface");
}

/* ---- Identity: dock, undock, destroy, recover ---- */
PartRecord[] Parts(uint first, int count)
{
    var p = new PartRecord[count];
    for (int i = 0; i < count; i++) p[i] = new PartRecord { Pid = first + (uint)i, Name = "part", Px = 0, Py = i * 2f, Pz = 0, Qx = 0, Qy = 0, Qz = 0, Qw = 1, RadiusM = 1 };
    return p;
}
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    h.Sample(10, State(0, Kerbin, r, v), true, true);
    h.Sample(20, State(0, Kerbin, r + new DVec3(0, 0, 30), v), true, true);
    h.SetComposition(10, 0, Parts(100, 3), 0, 2, 0);
    h.SetComposition(20, 0, Parts(200, 2), 0, 1, 0);

    /* Dock: 20 into 10 at t = 50. */
    h.Merge(20, 10, 50);
    h.Merge(20, 10, 50);
    var merged = new List<PartRecord>(Parts(100, 3)); merged.AddRange(Parts(200, 2));
    h.SetComposition(10, 50, merged.ToArray(), 0, 3, 0);
    Check(h.TryStateAt(20, 49, out _), "the absorbed craft reads as itself before the dock");
    Check(!h.TryStateAt(20, 51, out _), "and not at all after it");
    var e20 = h.IdentityOf(20, 49);
    Check(e20[e20.Count - 1].Kind == IdentityKind.MergedInto && e20[e20.Count - 1].Other == 10 && h.Track(20).EndUt == 50, "it ends merged into the survivor");
    int absorbed = 0;
    foreach (var e in h.IdentityOf(10, 60)) if (e.Kind == IdentityKind.Absorbed && e.Other == 20) absorbed++;
    Check(absorbed == 1, "the survivor records the merge once, though KSP fires it twice");
    Check(h.CompositionAt(10, 49).Parts.Length == 3 && h.CompositionAt(10, 51).Parts.Length == 5, "the survivor's composition changes at the dock");
    Check(!h.SetComposition(10, 60, merged.ToArray(), 0, 3, 0), "an unchanged part set adds no composition");

    /* Undock: 30 comes off 10 at t = 80. */
    h.Split(10, 30, 80);
    h.SetComposition(10, 80, Parts(100, 3), 0, 2, 0);
    h.Sample(30, State(80.02, Kerbin, r + new DVec3(0, 0, 5), v), true, true);
    h.SetComposition(30, 80.02, Parts(200, 2), 0, 1, 0);
    var t30 = h.Track(30);
    Check(t30.ParentPid == 10 && t30.Identity[1].Kind == IdentityKind.SplitFrom, "the new craft's history starts with a link to its parent");
    Check(!h.TryStateAt(30, 79, out _), "before the split the new craft has no state of its own");
    Check(h.CompositionAt(10, 79).Parts.Length == 5, "its parts are inside the parent's composition before the split");
    bool off = false;
    foreach (var e in h.IdentityOf(10, 60)) off |= e.Kind == IdentityKind.SplitOff && e.Other == 30;
    Check(off, "the parent records what came off it");

    /* Part loss and destroy. */
    h.PartLost(10, 102, 90);
    h.PartLost(10, 102, 90);
    h.SetComposition(10, 90, Parts(100, 2), 0, 1, 0);
    Check(h.CompositionAt(10, 91).Parts.Length == 2, "part loss is a composition change");
    h.Destroyed(10, 100, h.Generation);
    Check(h.TryStateAt(10, 99.9, out _) && !h.TryStateAt(10, 100.1, out _), "a destroyed craft reads up to its end, for its ghost, and not after");
    Check(h.Track(10).Ended && h.Track(10).EndKind == IdentityKind.Destroyed, "the end says destroyed");
    h.Recovered(30, 120);
    Check(h.Track(30).EndKind == IdentityKind.Recovered, "a recovered craft ends recovered");
    int tracks = 0;
    foreach (var _ in h.Tracks) tracks++;
    Check(tracks == 3, "ended and merged-away craft stay in the craft set for the cull");

    h.Trim(100 + h.HorizonS + 1);
    Check(h.Track(10) == null && h.Track(20) == null && h.Track(30) != null, "an ended craft leaves the ring once its end is older than the horizon");
}

/* ---- Horizon and memory cap ---- */
{
    var h = NewRing();
    Check(Near(h.HorizonS, 2.4e11 / 299792458.0, 1e-6), $"the horizon is the system's diameter over the light speed ({h.HorizonS:F0} s)");
    h.SetLightSpeed(299792458.0 * 1e-3);
    Check(Near(h.HorizonS, 2.4e11 / 299792.458, 1e-3), "a slower light speed lengthens it");
    h.SetLightSpeed(299792458.0);

    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    h.Sample(1, State(0, Kerbin, r, v), true, true);
    for (int i = 1; i <= 2000; i++) h.Sample(1, State(i, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    h.Trim(2000);
    var t = h.Track(1);
    Check(t.First.Ut <= h.FloorUt && t.Find(h.FloorUt, out _, out _), "trimming keeps an entry at or before the floor");
    Check(t.EntryCount < 1000, $"and drops whole chunks before it ({t.EntryCount} of 2001 entries kept)");
    Check(h.TryStateAt(1, h.FloorUt + 0.5, out _) && !h.TryStateAt(1, h.FloorUt - 1, out _), "reads stop at the floor");

    var m = NewRing();
    m.MemoryCapBytes = 1024 * 1024;
    m.SetLightSpeed(1);
    for (int i = 0; i <= 20000; i++)
        for (uint k = 1; k <= 5; k++)
            m.Sample(k, State(i * 0.1, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    Check(m.Bytes <= m.MemoryCapBytes, $"a ring far over its cap is held to it ({m.Bytes} of {m.MemoryCapBytes} bytes)");
    Check(m.FloorUt > 1000 && m.TryStateAt(3, 1999, out _), $"the oldest went first (floor {m.FloorUt:F0} s)");

    var inf = NewRing();
    inf.MemoryCapBytes = 50 * 1024;
    inf.SystemDiameterM = double.PositiveInfinity;
    for (int i = 0; i <= 5000; i++) inf.Sample(1, State(i * 0.1, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    Check(inf.Bytes <= inf.MemoryCapBytes && double.IsPositiveInfinity(inf.HorizonS), "with no horizon the memory cap alone bounds the ring");
}

/* ---- Rewind ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    for (int i = 0; i <= 100; i++) h.Sample(1, State(i, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    h.Destroyed(1, 100, h.Generation);
    h.Sample(2, State(80, Kerbin, r, v), true, true);
    h.Split(1, 2, 80);
    h.Rewind(50);
    Check(h.Track(1).Last.Ut <= 50 && !h.Track(1).Ended, "a quickload drops what came after and undoes the destroy");
    Check(h.Track(2) == null, "a craft that began after the load UT is gone");
}

/* ---- Maxima for the cull ---- */
{
    var h = NewRing();
    double rp = 700000, e = 0.3, a = rp / (1 - e);
    double vp = Math.Sqrt(MuKerbin * (1 + e) / rp);
    h.Sample(1, State(0, Kerbin, new DVec3(rp, 0, 0), new DVec3(0, vp, 0)), true, true);
    var s = h.Track(1).BodySpheres[0];
    Check(s.Body == Kerbin && Near(s.RadiusM, a * (1 + e), 1) && Near(s.SpeedMs, vp, 1e-6), "a closed orbit's sphere is its apoapsis, its speed the periapsis speed");
    Check(Near(h.MaxInertialSpeed(h.Track(1)), vp + 9285, 1e-6), "the inertial speed adds Kerbin's own bound");

    double vEsc = Math.Sqrt(2 * MuKerbin / rp) * 1.1;
    h.Sample(2, State(0, Kerbin, new DVec3(rp, 0, 0), new DVec3(0, vEsc, 0)), true, true);
    Check(h.Track(2).BodySpheres[0].RadiusM == 84159286, "an open orbit's sphere is the SOI");

    h.Sample(2, State(1, Mun, new DVec3(300000, 0, 0), new DVec3(0, 500, 0)), true, true);
    Check(h.Track(2).BodySpheres.Count == 2, "one sphere per body occupied");
    Check(h.MaxInertialSpeed(h.Track(2)) >= 500 + 543 + 9285, "the Mun's sphere adds the Mun's and Kerbin's bounds");

    /* A suborbital arc whose periapsis is deep inside the body: Kepler reads go there too. */
    var sr = new DVec3(650000, 0, 0); var sv = new DVec3(100, 300, 0);
    h.Sample(3, State(0, Kerbin, sr, sv), true, true);
    double energy = (100.0 * 100 + 300 * 300) / 2 - MuKerbin / 650000;
    double hh = 650000.0 * 300, ecc = Math.Sqrt(1 + 2 * energy * hh * hh / (MuKerbin * MuKerbin)), rper = hh * hh / (MuKerbin * (1 + ecc));
    Check(Near(h.Track(3).BodySpheres[0].SpeedMs, Math.Sqrt(2 * (energy + MuKerbin / rper)), 1e-6), "a suborbital arc's speed is bounded at its periapsis, below the surface");
    double fastest = 0;
    for (double t = 0; t < 4000; t += 1) { LightHistoryMath.Kepler(sr, sv, MuKerbin, t, out _, out var vt); fastest = Math.Max(fastest, vt.Magnitude); }
    Check(fastest <= h.Track(3).BodySpheres[0].SpeedMs + 1e-6, "no Kepler read of it is faster than the bound");

    h.SetComposition(1, 0, Parts(1, 10), 0, 9, 0);
    h.SetComposition(1, 5, Parts(1, 3), 0, 2, 0);
    Check(Near(h.Track(1).MaxSizeM, 10, 1e-6), "the size bound keeps the larger craft after it lost parts");
    h.Sample(1, State(10000, Kerbin, new DVec3(rp, 0, 0), new DVec3(0, vp + 50, 0)), true, true);
    h.Trim(10000 + h.HorizonS);
    Check(Near(h.Track(1).MaxSizeM, 3, 1e-6), "and shrinks once the larger craft is older than the horizon");
}

/* ---- Departure: craft on rails through the tolerance gate, bodies off their Kepler paths ---- */
{
    /* Checked at the on-rails rate, 10 Hz, as the host does. */
    const double Check10 = 0.1;
    double r0 = 700000;
    var r = new DVec3(r0, 0, 0); var v = new DVec3(0, Math.Sqrt(MuKerbin / r0), 0);

    var stock = NewRing();
    for (double t = 0; t < 600; t += Check10)
    {
        LightHistoryMath.Kepler(r, v, MuKerbin, t, out var rt, out var vt);
        stock.Sample(1, State(t, Kerbin, rt, vt), gated: true, checkAttitude: false);
    }
    Check(stock.Track(1).EntryCount == 1, "a craft on rails keeping to its conic adds no entries");

    /* A mod that writes the craft's elements afresh every tick from where it is: the same path, new elements. */
    var rewritten = NewRing();
    var rr = r; var rv = v;
    for (double t = 0; t < 600; t += Check10)
    {
        rewritten.Sample(2, State(t, Kerbin, rr, rv), gated: true, checkAttitude: false);
        LightHistoryMath.Kepler(rr, rv, MuKerbin, Check10, out rr, out rv);
    }
    Check(rewritten.Track(2).EntryCount == 1, "elements rewritten every tick with no real departure add no entries");

    var h = NewRing();
    long n = 0;
    var pr = r; var pv = v;
    double sinceCheck = 0;
    var path = new System.Collections.Generic.List<KeyValuePair<double, DVec3>>();
    for (double t = 0; t < 600; t += Tick)
    {
        path.Add(new KeyValuePair<double, DVec3>(t, pr));
        sinceCheck += Tick;
        if (sinceCheck >= Check10 - 1e-9)
        {
            sinceCheck = 0;
            if (h.Sample(1, State(t, Kerbin, pr, pv), gated: true, checkAttitude: false)) n++;
        }
        /* A small third-body pull, as an n-body integration adds. */
        Step(ref pr, ref pv, MuKerbin, 0, Tick);
        pv = pv + new DVec3(0, 0, 1e-4) * Tick;
    }
    Console.WriteLine($"     craft on rails under a small pull, 10 min: {n} entries");
    Check(n > 1 && n < 100, "a craft on rails drifting off its conic is sampled, sparsely, by the tolerance gate");
    double worstM = 0;
    double startUt = h.Track(1).StartUt;
    for (int i = 0; i < path.Count; i += 97)
        if (path[i].Key >= startUt) worstM = Math.Max(worstM, h.TryStateAt(1u, path[i].Key, out var at) ? (at.Position - path[i].Value).Magnitude : double.PositiveInfinity);
    bool close = worstM < 5;
    Console.WriteLine($"     read back off the drifting path by at most {worstM:F2} m");
    Check(close, "and reads back within a few metres of its drifting path");

    double munPull = MuKerbin / (1.2e7 * 1.2e7), kerbinPull = MuSun / (1.36e10 * 1.36e10);
    Check(Near(h.BodyAccelBound(Mun, Kerbin), munPull, 1e-12) && Near(h.BodyAccelBound(Mun, Sun), munPull + kerbinPull, 1e-12)
        && h.BodyAccelBound(Kerbin, Kerbin) == 0, "a body on its Kepler path is pulled by at most its parent's Mu over its periapsis squared, summed up to the frame");
    var unknownPe = (HistoryBody[])bodies.Clone();
    unknownPe[Mun].PeriapsisM = 0;
    var noPe = new LightHistory { SystemDiameterM = 2.4e11 };
    noPe.SetBodies(unknownPe);
    Check(double.IsPositiveInfinity(noPe.BodyAccelBound(Mun, Kerbin)) && double.IsPositiveInfinity(noPe.BodyAccelBound(Mun, Sun))
        && Near(noPe.BodyAccelBound(Kerbin, Sun), kerbinPull, 1e-12), "a body with no known periapsis has no acceleration bound");

    /* Bodies: the Mun under a small pull, Kerbin on its Kepler path. */
    var mr = new DVec3(12000000, 0, 0); var mv = new DVec3(0, Math.Sqrt(MuKerbin / 12000000), 0);
    var kr = new DVec3(1.36e10, 0, 0); var kv = new DVec3(0, Math.Sqrt(MuSun / 1.36e10), 0);
    var pmr = mr; var pmv = mv;
    double latchedAt = double.NaN;
    for (double t = 0; t < 600; t += Tick)
    {
        LightHistoryMath.Kepler(mr, mv, MuKerbin, t, out var munKepler, out _);
        LightHistoryMath.Kepler(kr, kv, MuSun, t, out var kerbinAt, out var kerbinVel);
        h.ObserveBody(Kerbin, State(t, Sun, kerbinAt, kerbinVel), 0);
        h.ObserveBody(Mun, State(t, Kerbin, pmr, pmv), (pmr - munKepler).Magnitude);
        if (double.IsNaN(latchedAt) && h.IsOffKepler(Mun)) latchedAt = t;
        Step(ref pmr, ref pmv, MuKerbin, 0, Tick);
        pmv = pmv + new DVec3(0, 0, 1e-4) * Tick;
    }
    var munTrack = h.Track(LightHistory.BodyKey(Mun));
    Console.WriteLine($"     the pulled Mun left its Kepler path at {latchedAt:F1} s; {munTrack?.EntryCount ?? 0} entries in 10 min");
    Check(h.IsOffKepler(Mun) && munTrack != null && !h.IsOffKepler(Kerbin) && h.Track(LightHistory.BodyKey(Kerbin)) == null
        && h.BodiesOffKepler == 1, "a small pull on one body gives it a track and leaves the others without one");
    Check(h.TryBodyStateAt(Mun, latchedAt + 100, out var munAt) && munAt.Body == Kerbin && !h.TryBodyStateAt(Kerbin, 100, out _),
        "a body's track reads like a craft's, about its parent; a body on its Kepler path has nothing to read");
    Check(h.BodySpeedBound(Mun) >= 543 + 9285, "a body's track feeds its speed bound");
    Check(double.IsPositiveInfinity(h.BodyAccelBound(Mun, Kerbin)) && Near(h.BodyAccelBound(Kerbin, Sun), kerbinPull, 1e-12),
        "a body off its Kepler path has no acceleration bound; the bodies above it keep theirs");

    long gen = h.Generation;
    h.Sample(1, State(700, Kerbin, pr, pv), true, true);
    h.SampleBody(Mun, State(699.98, Kerbin, pmr, pmv));
    Check(h.Generation == gen, "a body sampled a tick back is not taken for a rewind");
    h.Rewind(latchedAt - 1);
    h.ObserveBody(Mun, State(latchedAt, Kerbin, mr, mv), 0);
    Check(h.IsOffKepler(Mun) && h.Track(LightHistory.BodyKey(Mun)).HasEntries,
        "once off its Kepler path a body stays latched through a rewind, so its track carries on");
}

/* ---- The frame each body's offset was written under (inverse rotation) ---- */
{
    /* Sun 0 orbited by Moho 6, Kerbin 1 and Duna 4, listed in that order; Mun 2 and Minmus 3 about Kerbin; Ike 5 about Duna. */
    var walk = new Walk
    {
        Children = new[] { new[] { 6, 1, 4 }, new[] { 2, 3 }, new int[0], new int[0], new[] { 5 }, new int[0], new int[0] },
        Parents = new[] { -1, 0, 1, 1, 0, 4, 0 },
        Reversed = new bool[7],
    };
    var order = new List<int>();
    BodyUpdateOrder.Walk(ref walk, 0, order);
    Check(string.Join(",", order) == "0,6,1,2,3,4,5", $"the planetarium walks depth first from the Sun ({string.Join(",", order)})");
    walk.Reversed[1] = walk.Reversed[2] = true;
    BodyUpdateOrder.Walk(ref walk, 0, order);
    Check(string.Join(",", order) == "2,1,3,0,6,4,5",
        $"with reversed drivers it starts at the bottom of the reversed chain and climbs after each one's subtree ({string.Join(",", order)})");
    walk.Reversed[1] = walk.Reversed[2] = false;
    BodyUpdateOrder.Walk(ref walk, 0, order);

    var prev = DQuat.FromRotationVector(new DVec3(0, 0.3, 0));
    /* The Mun's spin over one tick, the frame's turn while the Mun is under inverse rotation. */
    var spin = DQuat.FromRotationVector(new DVec3(0, 2 * Math.PI / 138984.0 * Tick, 0));
    var cur = (spin * prev).Normalized;
    var rot = new DQuat[7];
    Check(BodyUpdateOrder.Rotations(order, -1, prev, true, cur, rot) && rot.All(q => q.Equals(cur)), "with no body under inverse rotation every offset is under the current rotation");
    Check(BodyUpdateOrder.Rotations(order, 2, prev, true, cur, rot) && rot[0].Equals(prev) && rot[6].Equals(prev) && rot[1].Equals(prev)
        && rot[2].Equals(cur) && rot[3].Equals(cur) && rot[4].Equals(cur) && rot[5].Equals(cur),
        "with the Mun under inverse rotation, Moho and Kerbin were written before it turned the frame, the Mun and everything after under the new one");
    Check(!BodyUpdateOrder.Rotations(order, 2, prev, false, cur, rot), "with no previous rotation that cannot be told");
    Check(BodyUpdateOrder.Rotations(order, 0, prev, false, cur, rot) && rot.All(q => q.Equals(cur)), "but the root turning the frame needs none");
    Check(!BodyUpdateOrder.Rotations(order, 9, prev, true, cur, rot), "nor can a body under inverse rotation the walk never reaches");

    /* Kerbin written under last tick's frame: read under the current one it is off by the frame's turn times its distance; under its own it is exact. */
    var kerbin = new DVec3(1.3599840256e10, 0, 0);
    var written = prev.Rotate(kerbin);
    BodyUpdateOrder.Rotations(order, 2, prev, true, cur, rot);
    double naive = (cur.Conjugate.Rotate(written) - kerbin).Magnitude;
    double chosen = (rot[1].Conjugate.Rotate(written) - kerbin).Magnitude;
    Console.WriteLine($"     Kerbin under a Mun-turned frame: {naive:F0} m off read naively, {chosen:E1} m read under its own rotation");
    Check(naive > LightHistoryMath.PositionToleranceM && chosen < 1e-3, "reading each body under its own rotation leaves no false departure");

    var g = NewRing();
    g.ObserveBody(Mun, State(0, Kerbin, new DVec3(1.2e7, 0, 0), new DVec3(0, 543, 0)), 5);
    Check(g.IsOffKepler(Mun), "a latched body");
    g.Clear();
    Check(!g.IsOffKepler(Mun) && g.BodiesOffKepler == 0, "is forgotten when the ring is cleared for another game");
    Check(g.Games == 1, "and the ring counts the game it was cleared for");
}

/* ---- A body latched off its Kepler path keeps its first-seen path back to first sight ---- */
{
    var mr = new DVec3(12000000, 0, 0); var mv = new DVec3(0, Math.Sqrt(MuKerbin / 12000000), 0);
    var seed = State(0, Kerbin, mr, mv);
    var stock = NewRing();
    for (double t = Tick; t < 300; t += Tick)
    {
        LightHistoryMath.Kepler(mr, mv, MuKerbin, t, out var at, out var vel);
        stock.ObserveBody(Mun, State(t, Kerbin, at, vel), 0, seed);
    }
    Check(stock.Track(LightHistory.BodyKey(Mun)) == null && stock.BodiesOffKepler == 0, "a body that keeps to its first-seen path gets no track, seed or not");

    /* The body keeps to its first-seen orbit for 300 s, then a tick puts it 2 m off. */
    var h = NewRing();
    LightHistoryMath.Kepler(mr, mv, MuKerbin, 300, out var r300, out var v300);
    var off = r300 + new DVec3(0, 0, 2);
    h.ObserveBody(Mun, State(300, Kerbin, off, v300), 2, seed);
    var track = h.Track(LightHistory.BodyKey(Mun));
    double worst = 0;
    bool read = true;
    for (double t = 10; t < 300; t += 10)
    {
        LightHistoryMath.Kepler(mr, mv, MuKerbin, t, out var truth, out _);
        read &= h.TryBodyStateAt(Mun, t, out var s);
        if (read) worst = Math.Max(worst, (s.Position - truth).Magnitude);
    }
    Console.WriteLine($"     a body latched at 300 s reads back on its first-seen path within {worst:F3} m from first sight");
    Check(track != null && track.EntryCount >= 2 && read && worst < LightHistoryMath.PositionToleranceM,
        "on the latch the first-seen path starts its track, so instants from first sight read it instead of its present orbit");
    Check(h.TryBodyStateAt(Mun, 300, out var latched) && (latched.Position - off).Magnitude < 1e-6, "and the latch tick reads where the game had it");

    var later = NewRing();
    later.SampleBody(Mun, State(200, Kerbin, mr, mv));
    later.ObserveBody(Mun, State(300, Kerbin, off, v300), 2, seed);
    Check(!later.TryBodyStateAt(Mun, 100, out _), "a track that already has entries takes no seed before them");
}

/* ---- A craft off rails under inverse rotation: the frame its orbit was rebuilt under ---- */
{
    /*
     * Recorded on a Deck: a craft under its parachute near Kerbin's surface,
     * its state at the first entry here and every later entry, with whether it
     * sat one tick of Kerbin's turn ahead (1) or not (0), which came and went
     * with the frame rate. At touchdown the craft came to rest under the
     * entries marked 0; those marked 1 were 3.5 m east of it.
     */
    double t0 = 126142.28;
    var r0 = new DVec3(479566.29413914675, -1022.2218111540792, -364823.4845766992);
    var v0 = new DVec3(100.6804332257943, 0.012988667478311924, 144.1591747245976);
    var recorded = new (double Ut, int Ahead)[]
    {
        (126142.40, 0), (126142.52, 1), (126142.62, 0), (126142.72, 1), (126142.82, 1), (126142.92, 0), (126143.04, 1),
        (126143.14, 0), (126143.26, 0), (126143.38, 1), (126143.50, 0), (126143.62, 1), (126143.72, 0), (126143.84, 1),
        (126143.94, 0), (126144.08, 1), (126144.18, 0), (126144.28, 1), (126144.40, 0), (126144.52, 1), (126144.62, 0),
        (126144.76, 1), (126144.86, 0), (126144.96, 1), (126145.06, 0), (126145.20, 1), (126145.30, 0), (126145.40, 1),
        (126145.52, 0), (126145.64, 1), (126145.76, 0), (126145.90, 1), (126146.00, 0),
    };
    /* Kerbin spins about the ring's -Y; under inverse rotation a point fixed in the world turns with it in the ring's axes. */
    var spin = new DVec3(0, -2 * Math.PI / 21549.425, 0);
    DQuat DeRot(double ut) => DQuat.FromRotationVector(spin * (ut - t0));
    (DVec3 p, DVec3 v) Truth(double ut) { LightHistoryMath.Kepler(r0, v0, MuKerbin, ut - t0, out var p, out var v); return (p, v); }

    var raw = NewRing();
    var fixedRing = new LightHistory { SystemDiameterM = 2.4e11 };
    fixedRing.SetBodies(bodies);
    fixedRing.SetLightSpeed(299792458.0);
    raw.Sample(7, State(t0, Kerbin, r0, v0), true, false);
    fixedRing.Sample(7, State(t0, Kerbin, r0, v0), true, false);
    double worstFixed = 0, worstUpdateShift = 0;
    int ahead = 0, at = -1;
    int ticks = (int)Math.Round((recorded[recorded.Length - 1].Ut - t0) / Tick);
    for (int k = 1; k <= ticks; k++)
    {
        double ut = t0 + k * Tick, tracked = ut - Tick;
        while (at + 1 < recorded.Length && recorded[at + 1].Ut <= ut + 1e-6) at++;
        bool inFixedUpdate = at >= 0 && recorded[at].Ahead == 1;
        /* KSP: the world position of a tick back, turned to fixed axes under this tick's rotation when rebuilt in FixedUpdate, that tick's when in Update. */
        var then = Truth(tracked);
        var world = DeRot(tracked).Conjugate.Rotate(then.p);
        var worldV = DeRot(tracked).Conjugate.Rotate(then.v);
        var under = inFixedUpdate ? DeRot(ut) : DeRot(tracked);
        var x = under.Rotate(world);
        LightHistoryMath.Kepler(x, under.Rotate(worldV), MuKerbin, Tick, out var read, out var readV);

        var shift = TrackedFrame.Shift(x, world, DeRot(tracked));
        if (!inFixedUpdate) worstUpdateShift = Math.Max(worstUpdateShift, shift.Magnitude);
        else ahead++;
        worstFixed = Math.Max(worstFixed, (read + shift - Truth(ut).p).Magnitude);
        raw.Sample(7, State(ut, Kerbin, read, readV), true, false);
        fixedRing.Sample(7, State(ut, Kerbin, read + shift, readV), true, false);
    }
    var flips = new List<double>();
    for (int i = 0; i < recorded.Length; i++)
        if (recorded[i].Ahead != (i == 0 ? 0 : recorded[i - 1].Ahead)) flips.Add(recorded[i].Ut);
    var rawUts = new List<double>();
    foreach (var c in raw.Track(7).Chunks) for (int i = 0; i < c.Count; i++) if (c.Items[i].Ut > t0) rawUts.Add(c.Items[i].Ut);
    double gap = 0;
    {
        var t = raw.Track(7);
        HistoryEntry prev = default; bool have = false;
        foreach (var c in t.Chunks) for (int i = 0; i < c.Count; i++)
        {
            var e = c.Items[i];
            if (have) gap = Math.Max(gap, (((e.Position - prev.Position) * (1 / (e.Ut - prev.Ut)) - (e.Velocity + prev.Velocity) * 0.5) * (e.Ut - prev.Ut)).Magnitude);
            prev = e; have = true;
        }
    }
    Console.WriteLine($"     {ahead} of {ticks} ticks rebuilt a turn ahead; read as KSP leaves it: {rawUts.Count} entries, chord off the velocities by up to {gap:F2} m; shifted: {fixedRing.Track(7).EntryCount - 1} entries, {worstFixed:E1} m off");
    /* A gap of exactly 0.1 s can round either side of the gate's minimum, so a flip may come a tick late. */
    Check(rawUts.Count == flips.Count && rawUts.Zip(flips, (a, b) => a - b > -1e-6 && a - b < Tick + 1e-6).All(x => x),
        "read as KSP leaves it, the recorded pattern of rebuilds gives an entry at every flip the Deck recorded, and only there");
    Check(Near(gap, 3.51, 0.02), "each one a tick of Kerbin's turn from the last, as recorded");
    Check(worstUpdateShift < 1e-3, "an orbit rebuilt in Update is read as it is");
    Check(worstFixed < 1e-3, "shifted onto its rebuild, every tick's read is where the craft was");
    Check(fixedRing.Track(7).EntryCount == 1, "and a craft that keeps to its path adds no entries");

    /* The guard: a tick's turn passes, a position read in the wrong axes does not. */
    var oneTick = TrackedFrame.Shift(DeRot(t0 + Tick).Rotate(r0), r0, DeRot(t0));
    Check(Near(oneTick.Magnitude, 3.51, 0.02) && TrackedFrame.Plausible(oneTick, spin, r0, Tick), "a shift of one tick's turn is taken");
    var swapped = TrackedFrame.Shift(r0, new DVec3(r0.X, r0.Z, r0.Y), DQuat.Identity);
    Check(!TrackedFrame.Plausible(swapped, spin, r0, Tick), $"a position in swapped axes, {swapped.Magnitude:F0} m off, is refused");
    Check(!TrackedFrame.Plausible(oneTick * 5, spin, r0, Tick), "as is five ticks' turn");
    Check(TrackedFrame.Plausible(new DVec3(0.005, 0, 0), default, r0, Tick) && !TrackedFrame.Plausible(new DVec3(1, 0, 0), default, r0, Tick),
        "a body that does not turn allows rounding and nothing more");

    /* The host reads both sides in world axes: the orbit's z-up read swapped, orbitDriver.pos as KSP leaves it, swizzled back. */
    string Here([CallerFilePath] string path = "") => path;
    string host = System.IO.File.ReadAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Here()), "..", "Kerbcast", "LightHistoryHost.cs"));
    int from = host.IndexOf("private DVec3 RawTrackedShift(", StringComparison.Ordinal);
    string shiftSrc = from < 0 ? "" : host.Substring(from, host.IndexOf("\n        }\n", from, StringComparison.Ordinal) - from);
    Check(shiftSrc.Contains("getRelativePositionAtUT(d.lastTrackUT).xzy") && shiftSrc.Contains("D(d.pos)") && !shiftSrc.Contains("d.pos.xzy"),
        "the shift reads the orbit swapped to world axes and orbitDriver.pos unswapped");
    Check(shiftSrc.Contains("TrackedFrame.Plausible(") && host.Contains("var shift = RawTrackedShift(v, deRot, out bool plausible);\n            if (plausible) return shift;"),
        "and applies only a shift the guard passes");
}

/* ---- Ghosts: a relaunch under an id whose craft ended ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    h.Sample(5, State(0, Kerbin, r, v), true, true);
    h.Sample(6, State(0, Kerbin, r, v), true, true);
    h.Merge(5, 6, 50);
    h.Sample(5, State(80, Kerbin, r * 1.1, v), true, true);
    var live = h.Track(LightHistory.CraftKey(5));
    Check(live != null && !live.Ended && live.StartUt == 80, "a craft that appears under an ended id gets a fresh track");
    Check(h.TrackFor(5, 40).IsGhost && h.TryStateAt(h.TrackFor(5, 40), 40, out _), "the earlier life is a ghost, still readable before its end");
    Check(!h.TryStateAt(h.TrackFor(5, 60), 60, out _), "and nothing is drawn between the merge and the relaunch");
    var ghostEvents = h.TrackFor(5, 40).Identity;
    Check(ghostEvents[ghostEvents.Count - 1].Kind == IdentityKind.MergedInto, "the ghost keeps its identity events");

    h.Recovered(5, 120);
    h.Sample(5, State(150, Kerbin, r, v), true, true);
    int ghosts = 0;
    foreach (var t in h.Tracks) if (t.IsGhost && t.Pid == 5) ghosts++;
    Check(ghosts == 2 && h.TrackFor(5, 100).StartUt == 80, "launch, recover and relaunch: each life its own track");
    h.Rewind(100);
    Check(!h.Track(LightHistory.CraftKey(5)).IsGhost && h.Track(LightHistory.CraftKey(5)).StartUt == 80 && !h.Track(LightHistory.CraftKey(5)).Ended,
        "a rewind to before the relaunch brings the earlier life back as the live track");
}

/* ---- A recovery queued before a quickload is not stamped on the loaded timeline ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    for (int i = 0; i <= 100; i++) h.Sample(7, State(i, Kerbin, r, v), true, true);
    long queuedAt = h.Generation;
    h.Rewind(40);
    h.Recovered(7, 100, queuedAt);
    var t = h.Track(LightHistory.CraftKey(7));
    Check(t != null && !t.Ended && h.LatestUt <= 40, "a recovery from before the quickload neither ends the craft nor runs time ahead");
    h.Recovered(7, 41, h.Generation);
    Check(h.Track(LightHistory.CraftKey(7)).Ended, "one queued on the loaded timeline still ends it");
}

/* ---- A rewind across a relaunch restores the earlier life intact ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    for (int i = 0; i < 1200; i++) h.Sample(1, State(i, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    h.Destroyed(1, 1200, h.Generation);
    h.Sample(1, State(1300, Kerbin, r, v), true, true);
    h.Rewind(1250);
    for (int i = 0; i < 3000; i++) h.Sample(2, State(1250 + i, Kerbin, r + new DVec3(0, 0, -7 * i), v), true, true);
    var t = h.TrackFor(1, 100);
    bool clean = t != null && !t.IsGhost;
    int seen = 0;
    foreach (var c in t.Chunks)
        for (int i = 0; i < c.Count; i++, seen++)
            clean &= c.Items[i].Rz >= 0 && c.Items[i].Ut < 1201;
    Check(clean && seen == t.EntryCount, $"the restored track holds only its own entries ({seen}), none of another craft's");
}

/* ---- A destroy reported across a load ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    for (int i = 0; i <= 18; i++) h.Sample(1, State(i, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    h.PartLost(1, 77, 18);
    long stale = h.Generation;
    h.Rewind(6);
    h.Destroyed(1, 17, stale);
    Check(!h.Track(1).Ended, "a destroy queued in the old timeline is dropped after the rewind");
    h.Destroyed(1, 6, h.Generation);
    bool partLossLeft = false;
    foreach (var e in h.IdentityOf(1, 6)) partLossLeft |= e.Kind == IdentityKind.PartLoss;
    Check(h.Track(1).EndUt == 6 && !partLossLeft, "one from the loaded timeline lands after it, with the old part loss gone");

    var g = NewRing();
    for (int i = 0; i <= 15; i++) g.Sample(2, State(i, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    g.Destroyed(2, 15, g.Generation);
    g.Rewind(6.5);
    g.Destroyed(2, 6.5, g.Generation);
    Check(g.Track(2).Ended && g.Track(2).EndUt == 6.5, "a craft that ended later in the old timeline ends at its new destroy, not live forever");
}

/* ---- A load: craft the loaded game does not have end there ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    h.Sample(1, State(10, Kerbin, r, v), true, true);
    h.Sample(2, State(10, Kerbin, r, v), true, true);
    int ended = h.EndMissing(new HashSet<uint> { 1 }, 10);
    Check(ended == 1 && h.Track(2).EndKind == IdentityKind.Removed && !h.Track(1).Ended, "a craft missing from the loaded game ends as removed");
    h.Trim(10 + h.HorizonS + 1);
    Check(h.Track(2) == null, "and leaves once older than the horizon, instead of coasting forever");
}

/* ---- An SOI change under warp is stamped when it happened ---- */
{
    var h = NewRing();
    /* An escape from low Kerbin orbit; under warp the tick that sees the Mun's SOI comes late. */
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 3200, 0);
    h.Sample(1, State(0, Kerbin, r, v), false, false);
    LightHistoryMath.Kepler(r, v, MuKerbin, 20000, out var atExitR, out _);
    var atChange = State(20000, Mun, new DVec3(2.4e6, 0, 0), new DVec3(0, -300, 0));
    h.BodyChanged(1, atChange, 26000);
    var t = h.Track(1);
    Check(t.EntryCount == 3 && t.Last.Ut == 20000 && t.Last.Reason == HistoryReason.SoiChange, "the change is stamped at the patch start, not the late tick");
    Check(h.TryStateAt(1, 20500, out var after) && after.Body == Mun, "reads after it are about the new body");
    LightHistoryMath.Kepler(r, v, MuKerbin, 19999, out var at19999, out _);
    Check(h.TryStateAt(1, 19999, out var before) && before.Body == Kerbin && (before.Position - at19999).Magnitude < 1e-3, "reads before it are the old conic");
    double kerbinSphere = 0;
    foreach (var s in t.BodySpheres) if (s.Body == Kerbin) kerbinSphere = s.RadiusM;
    Check(kerbinSphere <= Math.Max(84159286, atExitR.Magnitude) + 1, "the old body's sphere covers only reads up to the change");
}

/* ---- An unloaded craft's SOI change under warp is stamped at its conic's epoch ---- */
{
    /*
     * The rig's MkI: unloaded since a scene switch rebuilt it from its save
     * record, so no patched conic solver ever set its StartUT (0), and its
     * last entry is thousands of seconds old. KSP's on-rails transition put
     * its new conic's epoch at the crossing, UT 52330.236, seen on the tick
     * at 52333.915.
     */
    const double lastUt = 3618.4, epoch = 52330.236, tickUt = 52333.915, patchStart = 0;
    double stale = Math.Min(Math.Max(patchStart, lastUt), tickUt);
    double at = LightHistoryMath.SoiChangeUt(patchStart, epoch, lastUt, tickUt);
    Check(stale == lastUt && at == epoch, "an unloaded craft's change is stamped at its conic's epoch, not its last entry");
    Check(LightHistoryMath.SoiChangeUt(20000, 20000, 0, 26000) == 20000, "a solved patch start and its epoch agree");
    Check(LightHistoryMath.SoiChangeUt(0, 1e9, lastUt, tickUt) == tickUt, "never later than the tick that saw it");
    Check(LightHistoryMath.SoiChangeUt(0, double.NaN, lastUt, tickUt) == lastUt, "no epoch falls back to the last entry");

    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 3200, 0);
    foreach (bool fixedUt in new[] { false, true })
    {
        var h = NewRing();
        h.Sample(1, State(lastUt, Kerbin, r, v), false, false);
        var atChange = State(fixedUt ? at : stale, Sun, new DVec3(1.36e10 + 8.4e7, 0, 0), new DVec3(0, 9300, 0));
        h.BodyChanged(1, atChange, tickUt);
        int before = h.TryStateAt(1, epoch - 0.001, out var s) ? s.Body : -1;
        int atSolved = h.TryStateAt(1, -1.4e8, out var s2) ? s2.Body : -1;
        bool holds = CommandCameraMath.TruthPathHolds(-1.4e8, epoch, Sun, atSolved, before);
        if (fixedUt) Check(before == Kerbin && !holds, "so a truth place solved back across that change is cut");
        else Check(before == Sun && holds, "while the last entry's stamp hides the change from the cut (the rig's failure)");
    }
}

/* ---- A mutation earlier than anything seen is a rewind ---- */
{
    var h = NewRing();
    double rewoundTo = double.NaN;
    h.Rewound += ut => rewoundTo = ut;
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    for (int i = 0; i <= 100; i++) h.Sample(1, State(i, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    h.Record(1, State(40, Kerbin, r, v), HistoryReason.Load);
    Check(rewoundTo == 40 && h.Track(1).Last.Ut == 40 && h.LatestUt == 40, "a load entry from before the latest UT rewinds first and stays sorted");
    h.Destroyed(1, 39.5, h.Generation);
    Check(rewoundTo == 40 && h.Track(1).EndUt == 39.5, "a deferred destroy a frame old is not a rewind");
}

/* ---- The cap does not thrash when the newest state alone is over it ---- */
{
    var h = NewRing();
    h.MemoryCapBytes = 200 * 1024;
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    for (uint k = 1; k <= 30; k++)
    {
        h.Sample(k, State(0, Kerbin, r, v), true, true);
        h.SetComposition(k, 0, Parts(1000 * k, 200), 0, 0, 0);
    }
    var sw = Stopwatch.StartNew();
    int samples = 0;
    for (int i = 1; i <= 2000; i++)
        for (uint k = 1; k <= 30; k++, samples++)
            h.Sample(k, State(i * 0.2, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    double us = sw.Elapsed.TotalMilliseconds * 1000 / samples;
    Console.WriteLine($"     30 craft of 200 parts under a 200 KB cap: {us:F2} us per sample, floor {h.FloorUt:F1} of {h.LatestUt:F1}");
    Check(us < 20, "a cap the newest state alone exceeds does not spin trimming on every sample");
    Check(h.FloorUt < h.LatestUt && h.TryStateAt(1, h.LatestUt, out _), "the floor stops short of the newest instant");
}

/* ---- Chunks: trimming drops whole chunks and maxima follow ---- */
{
    var h = NewRing();
    var r = new DVec3(700000, 0, 0);
    double vEsc = Math.Sqrt(2 * MuKerbin / 700000) * 1.1;
    h.Sample(1, State(0, Kerbin, r, new DVec3(0, vEsc, 0)), true, true);
    var v = new DVec3(0, 2246, 0);
    for (int i = 1; i <= 3000; i++) h.Sample(1, State(i, Kerbin, r + new DVec3(0, 0, 5 * i), v), true, true);
    Check(h.Track(1).BodySpheres[0].RadiusM == 84159286, "an early open orbit sets the sphere to the SOI");
    h.Trim(3000 + h.HorizonS - 1);
    Check(h.Track(1).BodySpheres[0].RadiusM < 84159286, "once its chunk is older than the floor the sphere shrinks back");
}

/* ---- Surface spin in double precision ---- */
{
    var spin = new DVec3(0, 0, 2 * Math.PI / 21549.425);
    var e = new HistoryState { Ut = 0, Body = Kerbin, Kind = HistoryKind.Surface, Position = new DVec3(600000, 0, 0), Attitude = DQuat.Identity, AngularVelocity = spin }
        .ToEntry(HistoryReason.Start);
    double dt = 1e8;
    var p = LightHistoryMath.Predict(e, MuKerbin, dt).Position;
    double ang = Math.IEEERemainder(spin.Z * dt, 2 * Math.PI);
    var exact = new DVec3(600000 * Math.Cos(ang), 600000 * Math.Sin(ang), 0);
    Check((p - exact).Magnitude < 1, $"a landed craft read 1e8 s on is where the body's turn puts it ({(p - exact).Magnitude:F4} m)");
}

/* ---- a coasting craft past the history's reach is drawn on its conic ---- */
{
    /*
     * A craft on a 300 km circle about the Mun, seen from Kerbin's surface at
     * c = 3e5, about 40 s of light time. Its history starts 10 s ago, so the
     * history cannot show it and its conic must, with the Mun at its own
     * light-time instant: the Mun moves about 21 km in that time, which is
     * what placing it about the Mun as it is now gets wrong.
     */
    double rc = 300000, wc = Math.Sqrt(MuMun / (rc * rc * rc));
    var tree = new ConicTree();
    var conic = new CircleConic { R = rc, W = wc };
    double t = 1000, c = 3e5;
    var lensOffset = new DVec3(600000, 0, 0);
    int frame = PastInstant.CommonAncestor(ref tree, Kerbin, Mun);
    Check(frame == Kerbin, "the Mun's craft is solved about Kerbin, the common ancestor");
    double bound = rc * wc * 1.1 + ConicTree.MunR * ConicTree.MunW * 1.1;
    var sight = PastInstant.OnConic(ref tree, conic, Mun, frame, Kerbin, lensOffset, t, c, bound, default);
    Check(sight.Found, $"the conic is solved at its light-time instant ({sight.Status})");
    conic.Offset(sight.Ut, out var rel);
    var munThen = ConicTree.MunAt(sight.Ut);
    double g = sight.Ut + (lensOffset - (munThen + rel)).Magnitude / c - t;
    Check(Math.Abs(g) < 1e-3 && t - sight.Ut > 35 && t - sight.Ut < 45, $"its light left it {t - sight.Ut:F3} s ago and arrives now (residual {g:E1} s)");
    Check((sight.About - (munThen + rel)).Magnitude < 1e-3, "it hangs from the Mun where the Mun was at that instant");
    Check((sight.About - (ConicTree.MunAt(t) + rel)).Magnitude > 10000, "not from the Mun as it is now");
    Check(sight.State.Body == Mun && (sight.State.Position - rel).Magnitude < 1e-9 && sight.State.Ut == sight.Ut,
        "its state holds its offset about the Mun at the instant, for drawing against the Mun as drawn");

    var ring = NewRing();
    const uint pid = 77;
    double start = t - 10;
    conic.Offset(start, out var r0);
    var v0 = new DVec3(-r0.Y * wc, r0.X * wc, 0);
    ring.Record(pid, State(start, Mun, r0, v0), HistoryReason.Start);
    var far = PastInstant.Craft(ring, pid, t, Kerbin, lensOffset, c, ref tree);
    Check(far.Status == PastStatus.Unseen && PastInstant.DrawnOnConic(far.Status, true),
        $"a history 10 s deep cannot show a craft 40 s of light away, so its conic does ({far.Status})");
    var near = PastInstant.Craft(ring, pid, t, Kerbin, lensOffset, 1e8, ref tree);
    Check(near.Found && near.Ut >= start && !PastInstant.DrawnOnConic(near.Status, true),
        $"where the history reaches the instant it is drawn from the history ({near.Status})");
    Check(!PastInstant.DrawnOnConic(PastStatus.Unseen, false), "a craft under thrust is not put on a conic it is leaving");
    Check(!PastInstant.DrawnOnConic(PastStatus.Gone, true) && !PastInstant.DrawnOnConic(PastStatus.Unsolved, true),
        "nor is one whose last light has arrived, or whose solve did not settle");
}

/* ---- The delay-off gate ---- */
{
    var h = new LightHistory { SystemDiameterM = 2.4e11 };
    h.SetBodies(bodies);
    Check(!h.Active, "with no holder and no light speed the ring is off");
    h.SetReservationHeld(true);
    Check(h.Active && Near(h.HorizonS, 2.4e11 / 299792458.0, 1e-6), "a reservation turns it on; with no speed ever set the horizon uses real light speed");
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    h.Sample(1, State(0, Kerbin, r, v), true, true);
    h.SetLightSpeed(1e5);
    h.SetLightSpeed(1e6);
    Check(h.TrackCount == 1, "setting a speed while already on keeps the history");
    h.SetLightSpeed(null);
    Check(h.Active && Near(h.HorizonS, 2.4e11 / 1e5, 1e-6), "a reservation with no speed uses the slowest speed set in this game");
    h.SetReservationHeld(false);
    Check(!h.Active && h.TrackCount == 0, "releasing the reservation with no speed turns it off and empties it");
    h.SetLightSpeed(3e8);
    Check(h.Active && h.TrackCount == 0 && double.IsNegativeInfinity(h.LatestUt), "turning on again starts from an empty ring");
    h.Clear();
    Check(h.SlowestLightSpeed == 3e8, "a new game forgets the slowest speed of the last one");
}

/* ---- A dev speed outlasts the lock holder's ---- */
{
    var h = new LightHistory { SystemDiameterM = 2.4e11 };
    h.SetBodies(bodies);
    h.SetDevLightSpeed(3e5);
    Check(h.LightSpeed == 3e5 && h.Active, "the dev speed turns the ring on");
    h.SetReservationHeld(true);
    h.Sample(1, State(0, Kerbin, new DVec3(700000, 0, 0), new DVec3(0, 2246, 0)), true, true);
    h.SetLightSpeed(null);
    Check(h.LightSpeed == 3e5, "a holder that takes the lock with no speed leaves the dev speed standing");
    h.SetLightSpeed(299792458.0);
    Check(h.LightSpeed == 299792458.0, "a holder's own speed wins while it is set");
    h.SetLightSpeed(null);
    h.SetReservationHeld(false);
    Check(h.LightSpeed == 3e5 && h.Active && h.TrackCount == 1, "the lock let go, the dev speed is back and the history kept");
    h.SetDevLightSpeed(null);
    Check(!h.LightSpeed.HasValue && !h.Active, "with neither speed the ring is off");
}

/* ---- Per-tick cost ---- */
{
    var h = NewRing();
    double r0 = 700000;
    var r = new DVec3(r0, 0, 0); var v = new DVec3(0, Math.Sqrt(MuKerbin / r0), 0);
    var states = new HistoryState[20000];
    double t = 0;
    for (int i = 0; i < states.Length; i++)
    {
        states[i] = State(t, Kerbin, r, v);
        Step(ref r, ref v, MuKerbin, 0, Tick);
        t += Tick;
    }
    for (int i = 0; i < 2000; i++) h.Sample(1, states[i], true, true);
    var sw = Stopwatch.StartNew();
    for (int i = 2000; i < states.Length; i++) h.Sample(1, states[i], true, true);
    double perSample = sw.Elapsed.TotalMilliseconds * 1000 / (states.Length - 2000);
    sw.Restart();
    int reads = 0;
    for (int i = 0; i < 20000; i++) if (h.TryStateAt(1, (i % 18000) * Tick, out _)) reads++;
    double perRead = sw.Elapsed.TotalMilliseconds * 1000 / 20000;
    Console.WriteLine($"     cost on this machine: {perSample:F2} us per gated sample of a loaded craft, {perRead:F2} us per read");
    Check(perSample < 50 && reads > 0, "a gated sample costs microseconds");
}

/* ---- a craft's centre of mass moving with the same parts ---- */
{
    double r0 = 700000, vc = Math.Sqrt(MuKerbin / r0);
    var parts = new[] { new PartRecord { Pid = 10, Name = "a", Qw = 1, RadiusM = 1 }, new PartRecord { Pid = 11, Name = "b", Py = 2, Qw = 1, RadiusM = 1 } };
    var moving = NewRing();
    moving.Record(1, State(0, Kerbin, new DVec3(r0, 0, 0), new DVec3(0, vc, 0)), HistoryReason.Start);
    moving.SetComposition(1, 0, parts, 0, 0, 0);
    moving.SetComposition(1, 5, parts, 0, 0.05f, 0);
    float stayed = moving.CompositionAt(1, 10).ComY;
    long bytesBefore = moving.Bytes;
    moving.MoveCom(1, 10, 0, 2, 0);
    var moved = moving.CompositionAt(1, 10);
    var earlier = moving.CompositionAt(1, 7);
    Check(stayed == 0 && moved.ComY == 2 && Math.Abs(moved.SizeM - 3) < 1e-6 && earlier.ComY == 0 && ReferenceEquals(moved.Parts, earlier.Parts)
        && moving.Bytes - bytesBefore == LightHistory.CompositionBytes,
        "a centre of mass moved past the tolerance starts a record sharing the parts, and earlier instants keep theirs");
}

/* ---- the ring in a save ---- */
{
    double r0 = 700000, vc = Math.Sqrt(MuKerbin / r0);
    PartRecord[] SaveParts(params uint[] ids)
    {
        var parts = new PartRecord[ids.Length];
        for (int i = 0; i < ids.Length; i++)
            parts[i] = new PartRecord { Pid = ids[i], Name = "part" + (ids[i] % 3), Px = i, Qw = 1, RadiusM = 1.5f };
        return parts;
    }
    LightHistory Built()
    {
        var h = NewRing();
        h.Record(1, State(0, Kerbin, new DVec3(r0, 0, 0), new DVec3(0, vc, 0)), HistoryReason.Start);
        h.SetComposition(1, 0, SaveParts(10, 11, 12), 0.1f, 0.2f, 0.3f);
        h.Record(2, State(0, Kerbin, new DVec3(-r0, 0, 0), new DVec3(0, -vc, 0)), HistoryReason.Start);
        h.SetComposition(2, 0, SaveParts(20), 0, 0, 0);
        /* A burn on craft 1: an entry a tick. */
        DVec3 r = new DVec3(r0, 0, 0), v = new DVec3(0, vc, 0);
        for (int i = 1; i <= 300; i++)
        {
            Step(ref r, ref v, MuKerbin, 5, 0.1);
            h.Record(1, State(100 + i * 0.1, Kerbin, r, v), HistoryReason.Departure);
        }
        h.Split(1, 3, 140);
        h.Record(3, State(140, Kerbin, r + new DVec3(5, 0, 0), v), HistoryReason.Start);
        h.SetComposition(3, 140, SaveParts(12), 0, 0, 0);
        h.SetComposition(1, 140, SaveParts(10, 11), 0, 0, 0);
        h.Merge(2, 1, 150);
        h.Destroyed(3, 160, h.Generation);
        /* Craft 3's id comes back: the old life is a ghost. */
        h.Record(3, State(170, Kerbin, new DVec3(0, r0, 0), new DVec3(-vc, 0, 0)), HistoryReason.Start);
        h.MoveCom(1, 175, 0.1f, 1.2f, 0.3f);
        h.PartLost(1, 11, 180);
        h.SetComposition(1, 180, SaveParts(10), 0, 0, 0);
        /* A panel opening, one torn off, a variant and an engine, and two cameras, one of them gone and back. */
        var cam = new object();
        var again = new object();
        for (int i = 0; i <= 300; i++)
        {
            double ut = 180 + i * 0.05;
            h.ObservePartState(1, 10, 0, StateChannel.Look, (float)Math.Min(1, Math.Max(0, (ut - 182) / 5)), false, ut);
            h.ObservePartState(1, 10, 2, StateChannel.Look, i < 100 ? 3 : 5, true, ut);
            h.ObservePartState(1, 10, 1, StateChannel.EnginePower, i < 50 ? 0 : i < 90 ? (i - 50) / 40f : 1, false, ut);
            h.ObservePartState(1, 10, 1, StateChannel.EngineState, (float)(i < 50 ? EngineFlags.None : EngineFlags.Ignited), true, ut);
            h.ObservePartState(3, 12, 0, StateChannel.Look, i < 200 ? 1 : PartStateHistory.Broken, false, ut);
            h.Aims.Observe(71, cam, ut, i * 0.2f, -i * 0.1f, 60);
            if (i < 100) h.Aims.Observe(72, cam, ut, 5, 6, 20);
            else if (i == 100) h.Aims.End(72, cam);
            else if (i > 200) h.Aims.Observe(72, again, ut, 0, 0, 40);
        }
        h.Trim(200);
        return h;
    }

    bool SameState(LightHistory a, LightHistory b, uint pid, uint part, byte module, StateChannel channel, double from, double to)
    {
        for (double ut = from; ut <= to; ut += 0.13)
        {
            double f = 0, u = 0;
            var sa = a.TrackFor(pid, ut)?.States;
            var sb = b.TrackFor(pid, ut)?.States;
            if (sa == null || sb == null || !sa.TryRead(part, module, channel, ut, out float va, ref f, ref u)
                || !sb.TryRead(part, module, channel, ut, out float vb, ref f, ref u) || va != vb) return false;
        }
        return true;
    }

    bool SameAim(LightHistory a, LightHistory b, uint camera, double from, double to)
    {
        for (double ut = from; ut <= to; ut += 0.13)
        {
            bool ha = a.Aims.TryAimAt(camera, ut, out var ca), hb = b.Aims.TryAimAt(camera, ut, out var cb);
            if (ha != hb || ca.Yaw != cb.Yaw || ca.Pitch != cb.Pitch || ca.Fov != cb.Fov) return false;
        }
        return true;
    }

    bool Same(LightHistory a, LightHistory b, uint pid, double from, double to)
    {
        for (double ut = from; ut <= to; ut += 0.37)
        {
            bool ha = a.TryStateAt(pid, ut, out var sa), hb = b.TryStateAt(pid, ut, out var sb);
            if (ha != hb) return false;
            if (ha && ((sa.Position - sb.Position).Magnitude > 1e-6 || sa.Body != sb.Body)) return false;
            var ca = a.CompositionAt(pid, ut);
            var cb = b.CompositionAt(pid, ut);
            if ((ca == null) != (cb == null) || (ca != null && (!ca.SameParts(cb) || ca.SizeM != cb.SizeM))) return false;
        }
        return true;
    }

    var src = Built();
    var bytes = src.Save(200, 1 << 20, out double floor);
    var dst = new LightHistory { SystemDiameterM = 2.4e11 };
    dst.SetBodies(bodies);
    bool loaded = dst.Load(bytes, 200, out string err);
    Check(loaded && err == null && dst.TrackCount == src.TrackCount && dst.EntryTotal == src.EntryTotal,
        $"a save loads back whole ({dst.TrackCount} tracks, {dst.EntryTotal} entries, {bytes.Length} bytes)");
    Check(Same(src, dst, 1, 0, 200) && Same(src, dst, 2, 0, 200) && Same(src, dst, 3, 0, 200),
        "every craft reads the same states and parts at every instant, through the burn");
    Check(dst.LoadNote == null && SameState(src, dst, 1, 10, 0, StateChannel.Look, 180, 195) && SameState(src, dst, 1, 10, 2, StateChannel.Look, 180, 195)
        && SameState(src, dst, 1, 10, 1, StateChannel.EnginePower, 180, 195) && SameState(src, dst, 1, 10, 1, StateChannel.EngineState, 180, 195)
        && SameState(src, dst, 3, 12, 0, StateChannel.Look, 180, 195), "how the parts looked and which engines ran come back");
    Check(SameAim(src, dst, 71, 175, 195) && SameAim(src, dst, 72, 175, 195) && dst.Aims.TryAimAt(72, 187, out var held) && held.Yaw == 5 && held.Fov == 20,
        "where the cameras pointed comes back, with the stretch no camera was there holding its last aim");

    /* Damage past the tracks, and a section from some later version. */
    int sections = bytes.AsSpan().LastIndexOf("STAT"u8);
    var bare = NewRing();
    Check(bare.Load(bytes.AsSpan(0, sections).ToArray(), 200, out _) && bare.LoadNote == null && bare.EntryTotal == src.EntryTotal
        && Same(src, bare, 1, 0, 200) && bare.TrackFor(1, 190).States == null && bare.Aims.CameraCount == 0,
        "a save that ends after the tracks, as earlier versions wrote them, loads with no looks and no aims");
    var torn = NewRing();
    Check(torn.Load(bytes.AsSpan(0, sections + 40).ToArray(), 200, out _) && torn.LoadNote != null && torn.EntryTotal == src.EntryTotal && torn.TrackFor(1, 190).States == null,
        "damage after the tracks drops the looks and aims and keeps the craft");
    var newer = NewRing();
    var extra = bytes.Concat(new byte[] { (byte)'N', (byte)'E', (byte)'W', (byte)'!', 3, 0, 0, 0, 1, 2, 3 }).ToArray();
    Check(newer.Load(extra, 200, out _) && newer.LoadNote == null && SameState(src, newer, 1, 10, 0, StateChannel.Look, 180, 195),
        "a section this version does not know is skipped");
    var shipped = NewRing();
    Check(shipped.Load(LightHistory.FromSaveText(OldSave.Text), 200, out string oldError) && oldError == null && shipped.TrackCount == 2 && shipped.EntryTotal == 6
        && shipped.TryStateAt(1, 150, out _) && shipped.CompositionAt(1, 150).Parts.Length == 3,
        $"a save written by version 1.13.2 loads ({oldError})");

    /* A piece that broke off with no finite place in its first frame, as the game gave one in a crash. */
    var crash = NewRing();
    crash.Record(1, State(10, Kerbin, new DVec3(123456.789, 0, 0), new DVec3(0, 2000, 0)), HistoryReason.Start);
    crash.Record(2, State(10, Kerbin, new DVec3(-123456.789, 0, 0), new DVec3(0, -2000, 0)), HistoryReason.Start);
    crash.Record(3, State(11, Kerbin, new DVec3(double.NaN, double.NaN, double.NaN), new DVec3(double.NaN, 0, 0)), HistoryReason.Split);
    Check(crash.UnusableEntries == 1 && !crash.TryStateAt(3, 11, out _) && crash.TryStateAt(1, 10.5, out _), "a state with no finite place is not recorded, and nothing else is lost");
    var crashBytes = crash.Save(12, 1 << 20, out _);
    var marked = BitConverter.GetBytes(-123456.789);
    int at = crashBytes.AsSpan().IndexOf(marked);
    BitConverter.GetBytes(double.NaN).CopyTo(crashBytes, at);
    var reread = NewRing();
    Check(at > 0 && reread.Load(crashBytes, 12, out string crashError) && crashError == null && reread.UnusableEntries == 1
        && reread.TryStateAt(1, 10.5, out _) && !reread.TryStateAt(2, 10.5, out _),
        "a saved entry with no finite place, as 1.13.2 could write, is left out and the rest of the history loads");

    var ghost = dst.TrackFor(3, 150);
    var live = dst.TrackFor(3, 180);
    Check(ghost != null && ghost.IsGhost && ghost.EndKind == IdentityKind.Destroyed && ghost.ParentPid == 1 && live != null && !live.IsGhost,
        "a ghost life comes back as a ghost, with its parent and its end");
    var merged = dst.Track(LightHistory.CraftKey(2));
    Check(merged != null && merged.Ended && merged.EndKind == IdentityKind.MergedInto && merged.EndUt == 150,
        "a merged craft keeps its end");
    int lossAt = -1;
    var events = dst.Track(LightHistory.CraftKey(1)).Identity;
    for (int i = 0; i < events.Count; i++) if (events[i].Kind == IdentityKind.PartLoss) lossAt = i;
    Check(lossAt >= 0 && events[lossAt].Other == 11 && dst.Bytes == src.Bytes, "identity events and the memory count come back");
    var comps = dst.Track(LightHistory.CraftKey(1)).Compositions;
    bool sharedBack = false;
    for (int i = 1; i < comps.Count; i++) sharedBack |= ReferenceEquals(comps[i].Parts, comps[i - 1].Parts) && comps[i].ComY != comps[i - 1].ComY;
    Check(sharedBack, "a record that only moved the centre of mass comes back sharing its parts");
    Check(dst.RestoredUt == 200 && dst.LatestUt == 200 && dst.FloorUt == src.FloorUt, "the loaded ring is marked as a save's, as of the load");

    /* Loaded earlier than the history runs: what came after is dropped. */
    var early = new LightHistory { SystemDiameterM = 2.4e11 };
    early.SetBodies(bodies);
    early.Load(bytes, 145, out _);
    Check(early.LatestUt == 145 && early.CompositionAt(1, 199).Parts.Length == 2
        && early.Track(LightHistory.CraftKey(2)).Ended == false && early.TrackFor(3, 145).IsGhost == false,
        "a load before the history's end drops what came after: no merge, no loss, no ghost");
    bool noLater = true;
    foreach (var t in early.Tracks)
        if (t.HasEntries && t.Last.Ut > 145) noLater = false;
    Check(noLater, "and no entry after the load UT is kept");

    /* The horizon: at real light speed with a 2.4e11 m system, about 800 s. */
    var old = NewRing();
    old.Record(5, State(0, Kerbin, new DVec3(r0, 0, 0), new DVec3(0, vc, 0)), HistoryReason.Start);
    for (int i = 1; i <= 20; i++) old.Record(5, State(i * 100, Kerbin, new DVec3(r0, i, 0), new DVec3(0, vc, 0)), HistoryReason.Departure);
    var horizonBytes = old.Save(2000, 1 << 20, out double hfloor);
    var back = new LightHistory { SystemDiameterM = 2.4e11 };
    back.SetBodies(bodies);
    back.Load(horizonBytes, 2000, out _);
    Check(Math.Abs(hfloor - (2000 - old.HorizonS)) < 1e-6 && !back.TryStateAt(5, hfloor - 1, out _) && back.TryStateAt(5, hfloor + 1, out _)
        && back.EntryTotal < old.EntryTotal,
        $"a save keeps the horizon back from its UT ({old.HorizonS:F0} s), and the entry a read at its floor starts from");

    /* The cap: the oldest instant kept rises until it fits. */
    int full = src.Save(200, 1 << 20, out _).Length;
    var capped = src.Save(200, full / 2, out double cfloor);
    Check(capped != null && capped.Length <= full / 2 && cfloor > floor, $"over the cap, a save keeps less ({capped?.Length} of {full} bytes, from UT {cfloor:F1})");
    Check(src.Save(200, 64, out _) == null, "under a cap not one track's newest instant can meet, nothing is saved");

    /* Over the cap at every floor: as many tracks as fit, craft still flying first, the smallest first. */
    var crowd = NewRing();
    for (uint k = 0; k < 20; k++)
    {
        crowd.Record(100 + k, State(0, Kerbin, new DVec3(r0 + k * 1000, 0, 0), new DVec3(0, vc, 0)), HistoryReason.Start);
        var ids = new uint[10 + k * 5];
        for (int i = 0; i < ids.Length; i++) ids[i] = 100000 + k * 1000 + (uint)i;
        crowd.SetComposition(100 + k, 0, SaveParts(ids), 0, 0, 0);
    }
    crowd.Record(900, State(0, Kerbin, new DVec3(0, r0, 0), new DVec3(-vc, 0, 0)), HistoryReason.Start);
    crowd.Destroyed(900, 100, crowd.Generation);
    crowd.Trim(100);
    long crowdMin = crowd.SizeAt(100, new Dictionary<PartRecord[], long>());
    int crowdCap = (int)(crowdMin / 2);
    var part = crowd.Save(100, crowdCap, out _, out int crowdDropped);
    var partBack = new LightHistory { SystemDiameterM = 2.4e11 };
    partBack.SetBodies(bodies);
    bool partLoaded = part != null && partBack.Load(part, 100, out _);
    bool smallestKept = partLoaded;
    int keptCraft = 0;
    for (uint k = 0; k < 20; k++)
    {
        bool kept = partBack.Track(LightHistory.CraftKey(100 + k)) != null;
        if (kept) keptCraft++;
        if (kept && k > 0 && partBack.Track(LightHistory.CraftKey(100 + k - 1)) == null) smallestKept = false;
    }
    Check(partLoaded && part.Length <= crowdCap && crowdDropped > 0 && partBack.TrackCount == crowd.TrackCount - crowdDropped && keptCraft > 0,
        $"a save over the cap at its newest instant keeps the tracks that fit ({partBack.TrackCount} of {crowd.TrackCount}, {part?.Length} of {crowdCap} bytes)");
    Check(smallestKept, "the smallest craft are kept");
    var allButEnded = crowd.Save(100, (int)crowdMin - 1, out _, out int endedDropped);
    var endedBack = new LightHistory { SystemDiameterM = 2.4e11 };
    endedBack.SetBodies(bodies);
    Check(allButEnded != null && endedBack.Load(allButEnded, 100, out _) && endedDropped == 1 && endedBack.Track(LightHistory.CraftKey(900)) == null && crowd.Track(LightHistory.CraftKey(900)) != null
        && endedBack.TrackFor(119, 90) != null,
        "every craft still flying is kept ahead of a destroyed one, however small its track");

    /* A save from before the history was saved, and a damaged one. */
    var none = NewRing();
    none.Record(9, State(0, Kerbin, new DVec3(r0, 0, 0), new DVec3(0, vc, 0)), HistoryReason.Start);
    bool ok = none.Load(null, 500, out err);
    Check(ok && none.TrackCount == 0 && none.LatestUt == 500 && none.RestoredUt == 500,
        "a save with no history starts the ring empty at the load: a distant craft shows only after its past instant passes it");
    var broken = (byte[])bytes.Clone();
    for (int i = 40; i < broken.Length; i += 7) broken[i] ^= 0x5a;
    var hurt = NewRing();
    ok = hurt.Load(broken, 200, out err);
    Check(!ok && err != null && hurt.TrackCount == 0, $"a damaged history is refused and the ring starts empty ({err})");
    ok = hurt.Load(new byte[] { 1, 2, 3 }, 200, out err);
    Check(!ok && hurt.TrackCount == 0, "and so is something that is not a history");

    /* A save's history survives the ring turning on, unless game time has passed. */
    var idle = new LightHistory { SystemDiameterM = 2.4e11 };
    idle.SetBodies(bodies);
    idle.Load(bytes, 200, out _);
    idle.SetLightSpeed(3e5);
    Check(idle.Active && idle.TrackCount == src.TrackCount, "turning on just after a load keeps the save's history");
    idle.Sample(1, State(200.5, Kerbin, new DVec3(r0, 0, 0), new DVec3(0, vc, 0)), gated: true, checkAttitude: false);
    Check(idle.RestoredUt == null, "the first sample makes it the ring's own");
    var later = new LightHistory { SystemDiameterM = 2.4e11 };
    later.SetBodies(bodies);
    later.Load(bytes, 200, out _);
    later.DropRestored();
    Check(later.Active && later.TrackCount == src.TrackCount,
        "a save's history held after a load keeps the ring on, so game time passing before the host asks again leaves no gap to drop it for");
    later.ReleaseRestored();
    Check(!later.Active && later.TrackCount == 0, "let go with nothing asking for history, the ring turns off empty");
    later.SetLightSpeed(3e5);
    Check(later.TrackCount == 0, "and turning on later starts it empty");

    /* The text a ConfigNode carries: cut at `//` as a comment, trimmed, split at the first `=`. */
    string ThroughConfigNode(string text)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < text.Length; i += 16 * 1024)
        {
            string line = "\t\td = " + text.Substring(i, Math.Min(16 * 1024, text.Length - i));
            int comment = line.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0) line = line.Substring(0, comment);
            int eq = line.IndexOf('=');
            sb.Append(line.Substring(eq + 1).Trim());
        }
        return sb.ToString();
    }
    var plain = Convert.ToBase64String(bytes);
    var saveText = LightHistory.ToSaveText(bytes);
    var carried = LightHistory.FromSaveText(ThroughConfigNode(saveText));
    bool sameBytes = carried.Length == bytes.Length && LightHistory.Crc32(carried) == LightHistory.Crc32(bytes);
    for (int i = 0; sameBytes && i < bytes.Length; i++) sameBytes = carried[i] == bytes[i];
    Check(saveText.IndexOfAny(new[] { '/', '+', '=' }) < 0 && sameBytes,
        $"the save's text has no `/`, `+` or `=` and comes through a ConfigNode whole ({plain.Split(new[] { "//" }, StringSplitOptions.None).Length - 1} `//` in plain base64)");
    Check(LightHistory.Crc32(System.Text.Encoding.ASCII.GetBytes("123456789")) == 0xCBF43926u, "the checksum is CRC-32");

    /* A save the ring wrote is skipped on the next load only while the ring still holds all of it. */
    var holder = Built();
    holder.Save(200, 1 << 20, out double holderFloor);
    long holderGen = holder.Generation;
    Check(holder.HoldsSave(holderGen, holderFloor), "a scene change after a save finds the ring still holding it");
    holder.SetLightSpeed(null);
    Check(!holder.HoldsSave(holderGen, holderFloor), "quit to the menu, which clears the ring, then resume: the save is read back");
    var flown = Built();
    flown.Save(200, 1 << 20, out double flownFloor);
    long flownGen = flown.Generation;
    for (int i = 1; i <= 40; i++) flown.Record(2000 + i, State(200 + i * 100, Kerbin, new DVec3(0, r0, 0), new DVec3(-vc, 0, 0)), HistoryReason.Start);
    flown.Trim(4200);
    Check(flown.FloorUt > flownFloor && !flown.HoldsSave(flownGen, flownFloor), "flown past the horizon after the save: the save is read back");

    /* Damage of every kind is refused without throwing. */
    var rng = new Random(7);
    bool neverThrew = true, emptyOnError = true;
    int refused = 0;
    for (int i = 0; i < 3000; i++)
    {
        byte[] hurtBytes;
        if (i % 3 == 0) hurtBytes = bytes.AsSpan(0, rng.Next(bytes.Length)).ToArray();
        else
        {
            hurtBytes = (byte[])bytes.Clone();
            for (int k = 0, n = 1 + rng.Next(8); k < n; k++) hurtBytes[rng.Next(hurtBytes.Length)] ^= (byte)(1 << rng.Next(8));
        }
        var fuzz = NewRing();
        try
        {
            if (!fuzz.Load(hurtBytes, 200, out _)) { refused++; emptyOnError &= fuzz.TrackCount == 0; }
        }
        catch (Exception) { neverThrew = false; }
    }
    Check(neverThrew && emptyOnError, $"3000 damaged histories never throw out of a load ({refused} refused, each leaving the ring empty)");

    /* Over the cap the floor is chosen by size, and the ring written once. */
    bool exactSize = true;
    foreach (double f in new[] { double.NegativeInfinity, 0.0, 120.0, 140.0, 150.0, 175.0, 199.0 })
        exactSize &= src.SizeAt(f, new Dictionary<PartRecord[], long>()) == src.Write(f, 200).Length;
    Check(exactSize, "the sizing pass gives exactly the length a save at each floor writes");
    int writesBefore = src.SaveWrites;
    var oneWrite = src.Save(200, full / 3, out double oneFloor);
    Check(oneWrite != null && oneWrite.Length <= full / 3 && src.SaveWrites == writesBefore + 1,
        $"over the cap a save is written once, at a floor its sizing chose ({oneWrite?.Length} of {full / 3} bytes, from UT {oneFloor:F1})");

    /* Before the bodies are known there is no horizon: the ring's own floor stands. */
    var noBodies = Built();
    noBodies.SystemDiameterM = 0;
    noBodies.Save(200, 1 << 20, out double noBodiesFloor);
    Check(noBodiesFloor == noBodies.FloorUt, $"a save before the bodies are known keeps the ring's floor ({noBodiesFloor})");
    var noBodiesLoaded = new LightHistory();
    noBodiesLoaded.Load(Built().Save(200, 1 << 20, out _), 200, out _);
    noBodiesLoaded.SetLightSpeed(299792458.0);
    double loadedFloor = noBodiesLoaded.FloorUt;
    noBodiesLoaded.Trim(200);
    Check(noBodiesLoaded.FloorUt == loadedFloor && noBodiesLoaded.TryStateAt(1, 100, out _),
        $"a trim before the bodies are known keeps a loaded save's history ({noBodiesLoaded.FloorUt})");

    /* A save written while a mod kept more than the light needs, loaded in a new session that has not asked yet. */
    var keptSrc = Built();
    keptSrc.SetKeep(1000);
    var keptBytes = keptSrc.Save(200, 1 << 20, out double keptFloor);
    var restarted = NewRing();
    restarted.SystemDiameterM = 3e10;
    restarted.SetReservationHeld(true);
    restarted.Load(keptBytes, 200, out _);
    double lightOnly = 200 - restarted.LightHorizonS;
    restarted.Trim(200);
    restarted.Save(200, 1 << 20, out double heldSaveFloor);
    Check(restarted.HoldingRestored && restarted.FloorUt == keptFloor && heldSaveFloor == keptFloor && restarted.TryStateAt(1, lightOnly - 1, out _),
        $"a save's longer history outlives trims and saves until the mod asks again (floor {restarted.FloorUt:F1}, light alone {lightOnly:F1})");
    restarted.SetKeep(1000);
    restarted.ReleaseRestored();
    restarted.Trim(200);
    Check(!restarted.HoldingRestored && restarted.FloorUt == keptFloor && restarted.TryStateAt(1, lightOnly - 1, out _),
        "asked again for as much, the mod keeps it all");
    restarted.SetKeep(0);
    restarted.Trim(200);
    Check(restarted.FloorUt >= lightOnly - 1e-6 && !restarted.TryStateAt(1, lightOnly - 1, out _),
        $"asked for none, the horizon trims it again (floor {restarted.FloorUt:F1})");
    var emptyLoad = NewRing();
    emptyLoad.Load(null, 200, out _);
    Check(!emptyLoad.HoldingRestored, "a save with no history holds nothing");

    var slow = new LightHistory();
    slow.SetLightSpeed(5e5);
    slow.RestoreSlowest(3e4);
    slow.RestoreSlowest(9e9);
    Check(slow.SlowestLightSpeed == 3e4, "the save's slowest speed comes back unless a slower one is set");

    /* Size and load time for a busy game: 500 coasting craft of 30 parts, and 10 craft burning at 1 g through the whole horizon, sampled every physics tick. */
    var busy = NewRing();
    for (uint k = 0; k < 500; k++)
    {
        busy.Record(100 + k, State(0, Kerbin, new DVec3(r0 + k * 1000, 0, 0), new DVec3(0, vc, 0)), HistoryReason.Start);
        var ids = new uint[30];
        for (int i = 0; i < ids.Length; i++) ids[i] = 100000 + k * 100 + (uint)i;
        busy.SetComposition(100 + k, 0, SaveParts(ids), 0, 0, 0);
    }
    double horizon = busy.HorizonS;
    for (uint k = 0; k < 10; k++)
    {
        DVec3 r = new DVec3(r0, k * 1e4, 0), v = new DVec3(0, vc, 0);
        busy.Record(1000 + k, State(0, Kerbin, r, v), HistoryReason.Start);
        for (int i = 1; i <= horizon * 50; i++)
        {
            Step(ref r, ref v, MuKerbin, 9.8, 0.02);
            busy.Sample(1000 + k, State(i * 0.02, Kerbin, r, v), gated: true, checkAttitude: false);
        }
    }
    const int CapChars = 4 * 1024 * 1024;
    var sw = Stopwatch.StartNew();
    var big = busy.Save(horizon, CapChars / 4 * 3, out double bigFloor);
    string text = LightHistory.ToSaveText(big);
    int plainCuts = Convert.ToBase64String(big).Split(new[] { "//" }, StringSplitOptions.None).Length - 1;
    sw.Stop();
    double saveMs = sw.Elapsed.TotalMilliseconds;
    sw.Restart();
    var reload = new LightHistory { SystemDiameterM = 2.4e11 };
    reload.SetBodies(bodies);
    reload.Load(LightHistory.FromSaveText(ThroughConfigNode(text)), horizon, out err);
    sw.Stop();
    Console.WriteLine($"     busy game: {busy.EntryTotal} entries in the ring, saved {reload.EntryTotal} from UT {bigFloor:F0} to {horizon:F0}: "
        + $"{text.Length / 1024} KB of text, save {saveMs:F0} ms, load {sw.Elapsed.TotalMilliseconds:F0} ms");
    Check(err == null && text.Length <= CapChars && reload.TrackCount == busy.TrackCount, $"a busy game's history fits the 4 MB cap with every craft kept, through a ConfigNode ({plainCuts} `//` plain base64 would have cut)");

    var quiet = NewRing();
    for (uint k = 0; k < 500; k++)
    {
        quiet.Record(100 + k, State(0, Kerbin, new DVec3(r0 + k * 1000, 0, 0), new DVec3(0, vc, 0)), HistoryReason.Start);
        var ids = new uint[30];
        for (int i = 0; i < ids.Length; i++) ids[i] = 100000 + k * 100 + (uint)i;
        quiet.SetComposition(100 + k, 0, SaveParts(ids), 0, 0, 0);
    }
    sw.Restart();
    string quietText = LightHistory.ToSaveText(quiet.Save(100, CapChars / 4 * 3, out _));
    sw.Stop();
    Console.WriteLine($"     500 coasting craft of 30 parts: {quietText.Length / 1024} KB of text, save {sw.Elapsed.TotalMilliseconds:F1} ms");
}

/*
 * A landed craft knocked off its ground for a tick (a part exploding under it)
 * gets a conic entry, whose angular velocity is its own tumble, then a surface
 * entry when it settles, whose angular velocity is its body's spin. A read
 * between them is a surface state, and a surface state is carried round its
 * body by that angular velocity for the light time: the tumble must not leak
 * into it, or the craft is drawn kilometres along the ground.
 */
{
    const int MunIndex = 2;
    double munSpin = 2 * Math.PI / 138984;
    var spin = new DVec3(0, 0, munSpin);
    var ground = new DVec3(202544, 0, 0);
    var tumble = new DVec3(0, 0.3, 0.1);
    var bounced = new HistoryState
    {
        Ut = 100, Body = MunIndex, Kind = HistoryKind.Conic, Position = ground,
        Velocity = DVec3.Cross(spin, ground) + ground.Normalized * 0.5, Attitude = DQuat.Identity, AngularVelocity = tumble,
    };
    var settledAt = DQuat.FromRotationVector(spin * 0.1).Rotate(ground);
    var settled = new HistoryState
    {
        Ut = 100.1, Body = MunIndex, Kind = HistoryKind.Surface, Position = settledAt,
        Velocity = DVec3.Cross(spin, settledAt), Attitude = DQuat.Identity, AngularVelocity = spin,
    };
    var a = bounced.ToEntry(HistoryReason.Departure);
    var b = settled.ToEntry(HistoryReason.Departure);
    var mid = LightHistoryMath.Interpolate(a, b, 100.05);
    double lightTime = 0.658;
    var drawn = PastInstant.AboutDrawnBody(mid, 100.05 + lightTime);
    var expected = DQuat.FromRotationVector(spin * (0.05 + lightTime)).Rotate(ground);
    Check(mid.Kind == HistoryKind.Surface, "a read between a bounce and the craft settling is a surface state");
    Check((drawn - expected).Magnitude < 1.0,
        $"a craft settling after a bounce is carried by its body's spin, not its own tumble ({(drawn - expected).Magnitude:F0} m off)");
    Check((mid.AngularVelocity - spin).Magnitude < 1e-12, "the surface read takes its body's spin as its angular velocity");
    var tumbling = LightHistoryMath.Interpolate(b, a, 100.05);
    Check(tumbling.Kind == HistoryKind.Conic && (tumbling.AngularVelocity - tumble).Magnitude < 1e-6,
        "a read toward a conic entry keeps the craft's own tumble");
    var both = settled;
    both.Ut = 100.2;
    var surfaceRead = LightHistoryMath.Interpolate(b, both.ToEntry(HistoryReason.Departure), 100.15);
    Check((surfaceRead.AngularVelocity - spin).Magnitude < 1e-12, "between two surface entries the spin is unchanged");
}

/* ---- Which craft held a part ---- */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    HistoryState At(double ut) => State(ut, Kerbin, r, v);
    PartRecord[] Both() { var all = new List<PartRecord>(Parts(100, 3)); all.AddRange(Parts(200, 2)); return all.ToArray(); }
    uint Holder(LightHistory ring, uint part, double ut)
    {
        if (!ring.TryHolderAt(part, ut, out var held)) return 0;
        return held.Part.Pid == part && ring.TryStateAt(held.Track, ut, out _) ? held.CraftPid : uint.MaxValue;
    }

    var h = NewRing();
    h.Sample(10, At(0), true, true);
    h.SetComposition(10, 0, Both(), 0, 3, 0);
    Check(Holder(h, 201, 5) == 10 && Holder(h, 999, 5) == 0 && Holder(h, 0, 5) == 0, "a part is held by the craft whose parts list it, and an unknown part by none");
    Check(Holder(h, 201, -1) == 0, "no craft holds a part before its record starts");

    /* Staging at 50, the pieces recorded on the next tick. */
    h.Split(10, 30, 50);
    Check(Holder(h, 201, 50) == 10, "at the split, before anything is recorded of the pieces, the parent holds the part");
    h.SetComposition(10, 50.02, Parts(100, 3), 0, 2, 0);
    h.SetComposition(30, 50.02, Parts(200, 2), 0, 1, 0);
    Check(Holder(h, 201, 50.03) == 10, "the parent answers while the new craft has parts but no state");
    h.PartsChanged(30, At(50.06));
    Check(Holder(h, 201, 50.03) == 10 && Holder(h, 201, 50.06) == 30 && Holder(h, 201, 60) == 30, "the new craft answers from its first state on");
    Check(Holder(h, 101, 60) == 10 && Holder(h, 201, 49) == 10, "what stayed is still the parent's, and the past is unchanged");
    Check(h.CameOff(30, 10) && !h.CameOff(10, 30) && !h.CameOff(30, 30), "the new craft came off its parent, not the other way round");

    /* A piece of the piece, both splits inside one tick. */
    h.Split(30, 31, 70);
    h.Split(31, 32, 70);
    h.SetComposition(30, 70.02, Parts(200, 1), 0, 0, 0);
    h.SetComposition(32, 70.04, Parts(201, 1), 0, 0, 0);
    h.PartsChanged(32, At(70.04));
    Check(Holder(h, 201, 70.03) == 30 && Holder(h, 201, 70.04) == 32 && h.CameOff(32, 10), "two splits in one tick still reach back to the craft that carried the part");

    /* Dock 32 into 10 at 80, recorded a tick later. */
    h.Merge(32, 10, 80);
    var docked = new List<PartRecord>(Parts(100, 3)); docked.AddRange(Parts(201, 1));
    h.SetComposition(10, 80.02, docked.ToArray(), 0, 4, 0);
    h.PartsChanged(10, At(80.02));
    Check(Holder(h, 201, 80) == 32 && Holder(h, 201, 80.01) == 10 && Holder(h, 201, 80.02) == 10, "a docked part goes from its own craft to the survivor with no gap");

    /* Undock at 90 under the id it had before, whose first life ended at the dock. */
    h.Split(10, 32, 90);
    h.SetComposition(10, 90.02, Parts(100, 3), 0, 2, 0);
    h.SetComposition(32, 90.02, Parts(201, 1), 0, 0, 0);
    h.PartsChanged(32, At(90.02));
    Check(Holder(h, 201, 90.01) == 10 && Holder(h, 201, 95) == 32 && Holder(h, 201, 75) == 32 && Holder(h, 201, 85) == 10, "an id used again names the right life of the craft at each instant");
    h.TryHolderAt(201, 75, out var first);
    h.TryHolderAt(201, 95, out var second);
    Check(first.Track != second.Track && first.Track.IsGhost && !second.Track.IsGhost, "each life is its own track");

    /* The part dies with its craft. */
    h.PartLost(32, 201, 100);
    h.Destroyed(32, 100, h.Generation);
    Check(Holder(h, 201, 100) == 32 && Holder(h, 201, 100.01) == 0, "a part that died is held up to that instant and by none after");

    h.TryHolderAt(201, 95, out _);
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1000; i++) h.TryHolderAt(201, 95, out _);
    Check(GC.GetAllocatedBytesForCurrentThread() - bytes == 0, "asking again allocates nothing");
    h.Rewind(85);
    Check(Holder(h, 201, 85) == 10 && Holder(h, 201, 75) == 32, "after going back in time the part is where it was then");
    h.Rewind(60);
    Check(Holder(h, 201, 60) == 30 && Holder(h, 201, 75) == 30, "and a dock that never happened holds nothing");

    /*
     * A craft breaking up: it ends at the instant its pieces come off, with
     * the one part that broke lost, and each piece's record starts a tick or
     * two later. A camera on a piece is held at every instant in between.
     */
    {
        var up = NewRing();
        up.Sample(40, At(0), true, true);
        up.SetComposition(40, 0, Parts(300, 4), 0, 3, 0);
        up.Split(40, 41, 30);
        up.PartLost(40, 300, 30);
        up.Destroyed(40, 30, up.Generation);
        up.SetComposition(41, 30.02, Parts(301, 3), 0, 2, 0);
        up.PartsChanged(41, At(30.02));
        /* Its centre of mass moves at the instant it ends, as fuel lines break. */
        up.MoveCom(41, 30.04, 0, 3, 0);
        up.Split(41, 42, 30.04);
        up.Destroyed(41, 30.04, up.Generation);
        up.SetComposition(42, 30.06, Parts(302, 2), 0, 1, 0);
        up.PartsChanged(42, At(30.06));
        int blank = 0;
        for (double t = 29.99; t <= 30.1; t += 0.001)
        {
            if (!up.TryHolderAt(303, t, out var held) || held.Part.Pid != 303
                || !up.TryStateAt(held.Track, Math.Max(t, held.Track.StartUt), out _)) blank++;
        }
        Check(blank == 0 && Holder(up, 303, 30) == 40 && Holder(up, 303, 30.03) == 41 && Holder(up, 303, 30.08) == 42,
            $"a part on a craft that breaks up is held at every instant, by each piece from its first state as it comes off ({blank} blank)");
        Check(Holder(up, 300, 30) == 40 && Holder(up, 300, 30.01) == 0, "and the part that broke is held by none after");
    }

    var lost = NewRing();
    lost.Sample(10, At(0), true, true);
    lost.SetComposition(10, 0, Parts(100, 3), 0, 2, 0);
    lost.PartLost(10, 102, 20);
    Check(Holder(lost, 102, 20) == 10 && Holder(lost, 102, 20.01) == 0 && Holder(lost, 101, 20.01) == 10, "a part lost from a craft that flies on ends when it died, not when the craft was next recorded");

    var trimmed = NewRing();
    for (int i = 0; i <= 3000; i++) trimmed.Sample(10, At(i), true, true);
    trimmed.SetComposition(10, 3000, Parts(100, 3), 0, 2, 0);
    trimmed.Trim(3000);
    Check(Holder(trimmed, 100, trimmed.FloorUt - 1) == 0 && Holder(trimmed, 100, 3000) == 10, "nothing is held before the ring's floor");
}

/* ---- A change of parts moves the centre of mass in one step ---- */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0); var jump = new DVec3(0, 0, 8);
    DVec3 Path(double ut)
    {
        LightHistoryMath.Kepler(r, v, MuKerbin, ut, out var p, out _);
        return p;
    }
    HistoryState On(double ut, DVec3 offset)
    {
        LightHistoryMath.Kepler(r, v, MuKerbin, ut, out var p, out var u);
        return State(ut, Kerbin, p + offset, u);
    }
    var h = NewRing();
    h.SetComposition(1, 0, Parts(1, 3), 0, 2, 0);
    h.Sample(1, On(0, default), true, true);
    h.Sample(1, On(0.98, default), true, true);
    h.Sample(1, On(1.0, default), true, true);
    long before = h.EntriesWritten;
    h.SetComposition(1, 1.02, Parts(1, 2), 0, 1, 0);
    h.PartsChanged(1, On(1.02, jump));
    Check(h.EntriesWritten == before + 2, "the old centre of mass is closed and the new one opened, inside the gate's rate cap");
    h.TryStateAt(1, 1.0199, out var old);
    h.TryStateAt(1, 1.02, out var now);
    h.TryStateAt(1, 0.5, out var half);
    Check((old.Position - Path(1.0199)).Magnitude < 0.01 && (half.Position - Path(0.5)).Magnitude < 0.01, "up to the change the craft reads about its old centre of mass");
    Check((now.Position - Path(1.02) - jump).Magnitude < 0.01, "and from the change on about its new one");
    Check(!h.Sample(1, On(1.02, jump), true, true), "the same tick's sample adds nothing");
    h.PartsChanged(1, On(1.02, jump * 2));
    h.TryStateAt(1, 1.02, out now);
    Check((now.Position - Path(1.02) - jump * 2).Magnitude < 0.01 && h.Track(1).Last.Ut == 1.02, "a second change at one instant replaces the first");
    h.TryStateAt(1, 1.0199, out old);
    Check((old.Position - Path(1.0199)).Magnitude < 0.01, "and leaves the old centre of mass alone");

    var fresh = NewRing();
    fresh.PartsChanged(5, On(3, default));
    Check(fresh.Track(5).EntryCount == 1 && fresh.Track(5).Last.Reason == HistoryReason.Start, "a craft's first state is its start");
}

/* ---- The host never records a dead craft's parts ---- */
{
    string Here([CallerFilePath] string path = "") => path;
    string host = System.IO.File.ReadAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Here()), "..", "Kerbcast", "LightHistoryHost.cs"));
    string Body(string from)
    {
        int start = host.IndexOf(from, StringComparison.Ordinal);
        return start < 0 ? "" : host.Substring(start, host.IndexOf("\n        }\n", start, StringComparison.Ordinal) - start);
    }
    string changed = Body("private void TakeChangedCompositions("), tick = Body("private void Tick()");
    Check(changed.Contains("!Recordable(v) || Lingering(v)") && tick.Contains("if (!Recordable(v)) continue;")
        && host.Contains("bool Recordable(Vessel v) => v != null && v.state != Vessel.State.DEAD"), "changed parts are recorded under the same dead-craft check as states");
    int taken = tick.IndexOf("TakeChangedCompositions(", StringComparison.Ordinal);
    Check(taken >= 0 && taken < tick.IndexOf("SampleVessel(", StringComparison.Ordinal),
        "and before the tick's samples, which would overwrite the last one about the old centre of mass");
}

/* ---- craft at rest on a body ---- */
{
    var spin = new DVec3(0, 0, 2.9e-4);
    HistoryState Ground(double ut, double up, double along) => new HistoryState
    {
        Ut = ut, Body = Kerbin, Kind = HistoryKind.Surface,
        Position = DQuat.FromRotationVector(spin * ut).Rotate(DQuat.FromRotationVector(new DVec3(0, 0, along / 600000)).Rotate(new DVec3(600000 + up, 0, 0))),
        Velocity = default, Attitude = DQuat.FromRotationVector(spin * ut), AngularVelocity = spin,
    };
    HistoryState WithSpin(HistoryState s) { s.Velocity = DVec3.Cross(s.AngularVelocity, s.Position); return s; }

    /* Dropped 0.8 m onto its legs, settling with a 2 s time constant. */
    var settle = NewRing();
    double worst = 0;
    for (int i = 0; i <= 50 * 60; i++) settle.Sample(1, WithSpin(Ground(i * 0.02, 0.8 * Math.Exp(-i * 0.01), 0)), true, true);
    foreach (double ut in new[] { 20.0, 30, 45, 60 })
    {
        settle.TryStateAt(1, ut, out var s);
        worst = Math.Max(worst, (s.Position - Ground(ut, 0.8 * Math.Exp(-ut * 0.5), 0).Position).Magnitude);
    }
    Check(worst <= LightHistoryMath.SurfaceToleranceM + 0.001, $"a craft that settled is within 5 cm of the ground it rests on ({worst:F3} m, {settle.EntryTotal} entries)");
    long rested = settle.EntryTotal;
    for (int i = 1; i <= 50 * 600; i++) settle.Sample(1, WithSpin(Ground(60 + i * 0.02, 0, 0)), true, true);
    Check(settle.EntryTotal - rested <= 1, $"at rest it adds nothing ({settle.EntryTotal - rested} entries in 10 min)");

    foreach (double speed in new[] { 0.5, 5.0, 30.0 })
    {
        var rover = NewRing();
        var bumps = new Random(3);
        for (int i = 0; i <= 50 * 120; i++) rover.Sample(1, WithSpin(Ground(i * 0.02, 0.1 * bumps.NextDouble(), speed * i * 0.02)), true, true);
        double rate = rover.EntryTotal / 120.0;
        Check(rate <= 1 / LightHistoryMath.MinIntervalS + 0.1, $"a rover at {speed} m/s keeps to the 10 Hz cap ({rate:F1} entries a second)");
    }
}

/* ---- fuel moving about in a craft at rest ---- */
{
    var landed = NewRing();
    landed.Record(1, new HistoryState { Ut = 0, Body = Kerbin, Kind = HistoryKind.Surface, Position = new DVec3(600000, 0, 0), Attitude = DQuat.Identity }, HistoryReason.Start);
    landed.SetComposition(1, 0, new[] { new PartRecord { Pid = 10, Name = "a", Qw = 1, RadiusM = 1 } }, 0, 0, 0);
    Check(!landed.MoveCom(1, 5, 0, 0.01f, 0) && landed.MoveCom(1, 10, 0, 0.05f, 0) && landed.CompositionAt(1, 11).ComY == 0.05f && landed.CompositionAt(1, 9).ComY == 0,
        "on a surface a centre of mass that moves 5 cm is followed, 1 cm is not");

    /* A craft on the pad whose centre of mass was first taken as its root (before KSP worked it out) has it taken again at rest, with an entry of its own. */
    var pad = NewRing();
    var spin = new DVec3(0, 0, 2.9e-4);
    HistoryState Resting(double ut) => new HistoryState
    {
        Ut = ut, Body = Kerbin, Kind = HistoryKind.Surface, AngularVelocity = spin,
        Position = DQuat.FromRotationVector(spin * ut).Rotate(new DVec3(600003, 0, 0)), Attitude = DQuat.FromRotationVector(spin * ut),
    };
    pad.Record(1, Resting(0), HistoryReason.Start);
    pad.SetComposition(1, 0, new[] { new PartRecord { Pid = 10, Name = "a", Qw = 1, RadiusM = 1 } }, 0, 0, 0);
    for (int i = 1; i <= 100; i++) pad.Sample(1, Resting(i * 0.02), true, true);
    long padEntries = pad.EntryTotal;
    /* The tick's own sample comes first, as LightHistoryHost.SampleVessel takes it. */
    pad.Sample(1, Resting(2.02), true, true);
    Check(pad.MoveCom(1, 2.02, -3, 0, 0), "a centre of mass 3 m from the one first taken is followed at rest");
    pad.PartsChanged(1, Resting(2.02));
    DVec3 RootAt(double ut)
    {
        pad.TryStateAt(1, ut, out var s);
        var c = pad.CompositionAt(1, ut);
        return s.Position - s.Attitude.Rotate(new DVec3(c.ComX, c.ComY, c.ComZ));
    }
    var trueRoot = DQuat.FromRotationVector(spin * 30).Rotate(new DVec3(600006, 0, 0));
    Check(pad.EntryTotal == padEntries + 1 && (RootAt(30) - trueRoot).Magnitude < 0.01 && pad.CompositionAt(1, 1).ComX == 0,
        $"so the craft is drawn where it stands from then on ({(RootAt(30) - trueRoot).Magnitude:F3} m off), with one entry more, and before then as it was recorded");
}

/* ---- Parts changing on a craft at rest ---- */
{
    var spin = new DVec3(0, 0, 2.9e-4);
    HistoryState Ground(double ut, double up)
    {
        var at = DQuat.FromRotationVector(spin * ut).Rotate(new DVec3(600000 + up, 0, 0));
        return new HistoryState { Ut = ut, Body = Kerbin, Kind = HistoryKind.Surface, Position = at, Velocity = DVec3.Cross(spin, at), Attitude = DQuat.FromRotationVector(spin * ut), AngularVelocity = spin };
    }
    double Off(LightHistory ring, double ut, double up) => ring.TryStateAt(1, ut, out var s) ? (s.Position - Ground(ut, up).Position).Magnitude : 999;

    /* It loses its top at 10, which drops its centre of mass by 30 cm: over the surface tolerance and far under the 1 m one. */
    var h = NewRing();
    h.SetComposition(1, 0, Parts(1, 3), 0, 2, 0);
    for (int i = 0; i < 500; i++) h.Sample(1, Ground(i * 0.02, 0.3), true, true);
    h.SetComposition(1, 10, Parts(1, 2), 0, 1.7f, 0);
    h.PartsChanged(1, Ground(10, 0));
    long changed = h.EntryTotal;
    for (int i = 500; i <= 3000; i++) h.Sample(1, Ground(i * 0.02, 0), true, true);
    Check(changed == 3 && h.EntryTotal == changed, $"a craft at rest that loses a part takes its two entries and no more ({changed}, then {h.EntryTotal})");
    Check(Off(h, 9.99, 0.3) < 0.001 && Off(h, 10, 0) < 0.001 && Off(h, 40, 0) < 0.001, "it stands about its old centre of mass up to that instant and about its new one from it");
    Check(h.CompositionAt(1, 9.99).ComY == 2 && h.CompositionAt(1, 10).ComY == 1.7f, "and its parts hang from the same two points, so the ones that stay do not move");

    /* Then it settles onto its legs from 0.8 m: the limit counts from the entries the change took. */
    var drop = NewRing();
    drop.SetComposition(1, 0, Parts(1, 3), 0, 2, 0);
    for (int i = 0; i < 500; i++) drop.Sample(1, Ground(i * 0.02, 0.8), true, true);
    drop.SetComposition(1, 10, Parts(1, 2), 0, 2, 0);
    drop.PartsChanged(1, Ground(10, 0.8));
    double Up(double ut) => 0.8 * Math.Exp(-(ut - 10) * 0.5);
    var at = new List<double>();
    for (int i = 501; i <= 3000; i++) if (drop.Sample(1, Ground(i * 0.02, Up(i * 0.02)), true, true)) at.Add(i * 0.02);
    bool spaced = at.Count > 1 && at[0] - 10 >= LightHistoryMath.SurfaceIntervalS - 1e-9;
    for (int i = 1; i < at.Count; i++) spaced &= at[i] - at[i - 1] >= LightHistoryMath.SurfaceIntervalS - 1e-9;
    double worst = 0;
    for (double ut = 20; ut <= 60; ut += 0.5) worst = Math.Max(worst, Off(drop, ut, Up(ut)));
    Check(spaced && worst <= LightHistoryMath.SurfaceToleranceM + 0.001, $"settling after the change keeps to 2 entries a second and ends within 5 cm ({at.Count} entries, {worst:F3} m)");

    /* A part a second falling off a wreck costs two entries each, on top of the limit. */
    var wreck = NewRing();
    for (int n = 0; n < 20; n++)
    {
        wreck.SetComposition(1, n, Parts(1, 30 - n), 0, 30 - n, 0);
        wreck.PartsChanged(1, Ground(n, 0.1 * (20 - n)));
        for (int i = 1; i < 50; i++) wreck.Sample(1, Ground(n + i * 0.02, 0.1 * (20 - n)), true, true);
    }
    Check(wreck.EntryTotal == 39, $"a wreck shedding a part a second takes two entries for each ({wreck.EntryTotal})");
    bool still = true;
    for (int n = 0; n < 20; n++) still &= Off(wreck, n + 0.99, 0.1 * (20 - n)) < 0.001 && Off(wreck, n, 0.1 * (20 - n)) < 0.001;
    Check(still, "and reads right on both sides of every change");
}

/* ---- How a part looked, followed from craft to craft ---- */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    HistoryState At(double ut) => State(ut, Kerbin, r, v);
    PartRecord[] With(params PartRecord[][] sets) { var all = new List<PartRecord>(); foreach (var set in sets) all.AddRange(set); return all.ToArray(); }
    double Look(LightHistory ring, uint part, double ut) => ring.TryPartStateAt(part, 0, StateChannel.Look, ut, out float look) ? Math.Round(look, 3) : -1;
    double Power(LightHistory ring, uint part, double ut) => ring.TryPartStateAt(part, 1, StateChannel.EnginePower, ut, out float power) ? Math.Round(power, 3) : -1;
    /* A stand-in reads by craft, from the craft that has the part in its parts then. */
    double ByCraft(LightHistory ring, uint pid, uint part, double ut)
    {
        double from = 0, until = 0;
        var states = ring.TrackFor(pid, ut)?.States;
        return states != null && states.TryRead(part, 0, StateChannel.Look, ut, out float look, ref from, ref until) ? Math.Round(look, 3) : -1;
    }

    var h = NewRing();
    h.Sample(10, At(0), true, true);
    h.SetComposition(10, 0, With(Parts(100, 2), Parts(200, 2)), 0, 0, 0);
    /* Part 200's panel opens from 20 to 30; 201 burns at 0.8 until it is staged off. */
    for (int i = 0; i <= 199; i++)
    {
        double ut = i * 0.25;
        h.ObservePartState(10, 200, 0, StateChannel.Look, (float)Math.Min(1, Math.Max(0, (ut - 20) / 10)), i == 0, ut);
        h.ObservePartState(10, 100, 0, StateChannel.Look, 0, i == 0, ut);
        h.ObservePartState(10, 201, 1, StateChannel.EnginePower, 0.8f, i == 0, ut);
    }
    h.Split(10, 30, 50);
    h.SetComposition(10, 50.02, Parts(100, 2), 0, 0, 0);
    h.SetComposition(30, 50.02, Parts(200, 2), 0, 0, 0);
    h.PartsChanged(30, At(50.02));
    Check(Look(h, 200, 25) == 0.5 && Look(h, 200, 49.99) == 1 && Look(h, 200, 50.01) == 1 && Look(h, 200, 50.02) == 1 && Look(h, 200, 70) == 1,
        "a panel reads the same just before and just after its part is staged off, before anything has looked at the new craft");
    Check(ByCraft(h, 30, 200, 50.02) == 1 && Power(h, 201, 50.03) == 0.8 && Power(h, 201, 49) == 0.8, "and so does the new craft's own record, engines included");
    Check(!h.Track(30).States.Lines.ContainsKey(PartStateHistory.KeyOf(100, 0, StateChannel.Look)), "a part that stayed is not copied to it");

    /* On its own it closes again, then docks back. */
    for (int i = 0; i <= 100; i++) h.ObservePartState(30, 200, 0, StateChannel.Look, (float)Math.Max(0, 1 - i * 0.02), i == 0, 60 + i * 0.1);
    h.ObservePartState(30, 200, 0, StateChannel.Look, 0, false, 79.9);
    h.Merge(30, 10, 80);
    h.SetComposition(10, 80.02, With(Parts(100, 2), Parts(200, 2)), 0, 0, 0);
    h.PartsChanged(10, At(80.02));
    Check(Look(h, 200, 65) == 0 && Look(h, 200, 62.5) == 0.5 && Look(h, 200, 80) == 0, "what it did on its own is read from its own craft");
    Check(Look(h, 200, 80.01) == 0 && Look(h, 200, 80.02) == 0 && ByCraft(h, 10, 200, 80.02) == 0,
        "docked back it is as it was when it docked, not as it was when it first left");
    Check(Look(h, 200, 40) == 1 && Look(h, 200, 49.99) == 1 && Look(h, 200, 25) == 0.5, "and the time before it left is unchanged");

    /* Undocks at 90 under the id its first life had, is looked at late, and is destroyed at 100. */
    h.ObservePartState(10, 200, 0, StateChannel.Look, 0, true, 80.02);
    h.ObservePartState(10, 200, 0, StateChannel.Look, 0.5f, true, 85);
    h.ObservePartState(10, 200, 0, StateChannel.Look, 0.5f, false, 89.9);
    h.Split(10, 30, 90);
    h.SetComposition(10, 90.02, Parts(100, 2), 0, 0, 0);
    h.SetComposition(30, 90.02, Parts(200, 2), 0, 0, 0);
    h.PartsChanged(30, At(90.02));
    Check(Look(h, 200, 90.01) == 0.5 && Look(h, 200, 90.02) == 0.5 && ByCraft(h, 30, 200, 90.02) == 0.5 && Look(h, 200, 65) == 0,
        "an id used again gives each life its own looks");
    h.ObservePartState(30, 200, 0, StateChannel.Look, PartStateHistory.Broken, true, 95);
    h.PartLost(30, 200, 100);
    h.Destroyed(30, 100, h.Generation);
    h.ObservePartState(30, 200, 0, StateChannel.Look, 0, true, 101);
    Check(Look(h, 200, 94) == 0.5 && Look(h, 200, 100) == 2 && Look(h, 200, 100.01) == -1, "a destroyed craft's looks read up to its end, with nothing after");

    /* The same through a save, a trim and a rewind. */
    foreach (double ut in new[] { 101.0, 85.0 })
    {
        var again = NewRing();
        bool ok = again.Load(h.Save(101, 1 << 20, out _), ut, out _) && again.LoadNote == null;
        for (double at = 0; at <= ut; at += 0.01)
        {
            double a = Math.Round(at, 2);
            ok &= Look(again, 200, a) == Look(h, 200, a) && Power(again, 201, a) == Power(h, 201, a);
        }
        Check(ok, $"all of it reads the same from a save loaded at {ut}");
    }
    double horizon = h.HorizonS;
    h.Sample(10, At(94 + horizon), true, true);
    h.Trim(94 + horizon);
    Check(h.FloorUt == 94 && Look(h, 200, 94) == 0.5 && Look(h, 200, 100) == 2, "a destroyed craft keeps its looks for as long as the ring keeps the craft");
    h.Trim(101 + horizon);
    Check(Look(h, 200, 100) == -1 && h.Track(30) == null, "and loses both together");

    var back = NewRing();
    back.Sample(10, At(0), true, true);
    back.SetComposition(10, 0, Parts(200, 2), 0, 0, 0);
    back.ObservePartState(10, 200, 0, StateChannel.Look, 1, true, 0);
    back.Split(10, 30, 50);
    back.SetComposition(30, 50.02, Parts(200, 2), 0, 0, 0);
    back.PartsChanged(30, At(50.02));
    back.Rewind(45);
    Check(Look(back, 200, 45) == 1 && back.TryHolderAt(200, 45, out var whole) && whole.CraftPid == 10 && back.Track(30) == null, "after going back past a split the part is on its old craft, as it looked there");

    /* Two docks before anything is recorded of the craft in the middle. */
    var chain = NewRing();
    foreach (uint pid in new uint[] { 1, 2, 3 })
    {
        chain.Sample(pid, At(0), true, true);
        chain.SetComposition(pid, 0, Parts(pid * 100, 1), 0, 0, 0);
    }
    chain.ObservePartState(3, 300, 0, StateChannel.Look, 1, true, 5);
    chain.Merge(3, 2, 10);
    chain.Merge(2, 1, 10);
    chain.SetComposition(1, 10.02, With(Parts(100, 1), Parts(200, 1), Parts(300, 1)), 0, 0, 0);
    Check(ByCraft(chain, 1, 300, 10.02) == 1, "a part that came through two docks at once keeps its look");

    /* A relaunch from the same craft file: the part ids are the old craft's, and nothing else is. */
    var relaunch = NewRing();
    relaunch.Sample(1, At(0), true, true);
    relaunch.SetComposition(1, 0, Parts(200, 2), 0, 0, 0);
    relaunch.ObservePartState(1, 200, 0, StateChannel.Look, 1, true, 0);
    relaunch.Destroyed(1, 10, relaunch.Generation);
    relaunch.Sample(2, At(20), true, true);
    relaunch.SetComposition(2, 20, Parts(200, 2), 0, 0, 0);
    Check(Look(relaunch, 200, 5) == 1 && Look(relaunch, 200, 20) == -1, "a craft that merely uses the same part ids starts with no looks");

    long bytes = chain.Bytes;
    chain.Trim(chain.HorizonS - 1);
    Check(chain.FloorUt == -1 && chain.Bytes == bytes, "looks brought along are counted when added as they are when recounted");
}

/* A leg's suspension settles under the craft's weight, by places that need not lie between 0 and 1. */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var h = NewRing();
    h.Sample(10, State(0, Kerbin, r, v), true, true);
    h.SetComposition(10, 0, Parts(200, 2), 0, 0, 0);
    for (int i = 0; i <= 40; i++)
    {
        double ut = i * 0.25;
        float z = (float)(-1.5 + Math.Min(1, ut / 5) * 0.6);
        h.ObservePartState(10, 200, 1, StateChannel.SuspensionX, 0, i == 0, ut);
        h.ObservePartState(10, 200, 1, StateChannel.SuspensionY, -0.12f, i == 0, ut);
        h.ObservePartState(10, 200, 1, StateChannel.SuspensionZ, z, i == 0, ut);
    }
    double Z(LightHistory ring, double ut) => ring.TryPartStateAt(200, 1, StateChannel.SuspensionZ, ut, out float z) ? Math.Round(z, 3) : double.NaN;
    var line = h.Track(10).States.Lines[PartStateHistory.KeyOf(200, 1, StateChannel.SuspensionZ)];
    Check(Z(h, 0) == -1.5 && Z(h, 2.5) == -1.2 && Z(h, 9) == -0.9 && line.Count <= 4, "a suspension settling is a slope between few corners, read part way along it");
    var again = NewRing();
    Check(again.Load(h.Save(10, 1 << 20, out _), 10, out _) && again.LoadNote == null && Z(again, 2.5) == -1.2
        && again.TryPartStateAt(200, 1, StateChannel.SuspensionY, 5, out float y) && Math.Abs(y + 0.12) < 1e-6, "and comes back from a save");

    /* A landing leg's suspensionPos as a save holds it, which ConfigNode.ParseVector3's float.Parse throws on. */
    const string SavedLeg = "(-1.03413947E-06, -0.120110095, -0.528138638)";
    bool threw = false;
    try
    {
        var pieces = SavedLeg.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        float.Parse(pieces[0], System.Globalization.CultureInfo.InvariantCulture);
    }
    catch (FormatException) { threw = true; }
    Check(threw && SavedVector.TryParse(SavedLeg, out float lx, out float ly, out float lz)
        && Math.Abs(lx + 1.03413947e-6) < 1e-12 && Math.Abs(ly + 0.120110095) < 1e-7 && Math.Abs(lz + 0.528138638) < 1e-7,
        "a saved leg's place in brackets is read, as ConfigNode.ParseVector3 could not");
    Check(SavedVector.TryParse("-7.19303372E-08, 0, 0.362444162", out _, out _, out float cz) && Math.Abs(cz - 0.362444162) < 1e-7
        && SavedVector.TryParse("1,2,3", out _, out _, out _), "and so is one written as ConfigNode writes a vector");
    bool none = true;
    foreach (string bad in new[] { null, "", "()", "(1, 2)", "(1, 2, 3, 4)", "(NaN, 0, 0)", "(1, Infinity, 0)", "(1,5, 2,5, 3,5)", "(a, b, c)" })
        none &= !SavedVector.TryParse(bad, out float bx, out float by, out float bz) && bx == 0 && by == 0 && bz == 0;
    Check(none, "an empty, short, long, not finite, comma-decimal or garbled place is no place, and throws nothing");
}

/* An engine's shroud is on while something hangs below it and it has not been jettisoned, and the record keeps it as it was at each instant. */
{
    Check(ShroudLook.IsShown(false, false, false, true) && !ShroudLook.IsShown(false, false, false, false),
        "a shroud shows with a part on its bottom node, and not on an engine with nothing below");
    Check(!ShroudLook.IsShown(true, false, false, true) && !ShroudLook.IsShown(false, true, false, true),
        "jettisoned, or hidden in the editor, it stays off whatever is attached");
    Check(ShroudLook.IsShown(false, false, true, false) && !ShroudLook.IsShown(true, false, true, false),
        "a module that ignores nodes shows its panels until they are jettisoned");
    Check(ShroudLook.IsShown(ShroudLook.Of(false, false, false, true)) && !ShroudLook.IsShown(ShroudLook.Of(false, false, false, false)),
        "and its recorded look reads back the same");

    /* A decoupler below until staging at 30 jettisons the shroud. */
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var h = NewRing();
    h.Sample(6, State(0, Kerbin, r, v), true, true);
    h.SetComposition(6, 0, Parts(60, 2), 0, 0, 0);
    for (int i = 0; i <= 200; i++)
    {
        double ut = 0.1 + i * 0.25;
        h.ObservePartState(6, 60, 4, StateChannel.Look, ShroudLook.Of(ut >= 30, false, false, ut < 30), true, ut);
    }
    bool Shown(LightHistory ring, double ut) => ring.TryPartStateAt(60, 4, StateChannel.Look, ut, out float look) && ShroudLook.IsShown(look);
    Check(Shown(h, 5) && Shown(h, 29.9) && !Shown(h, 30.1) && !Shown(h, 50), "on until the staging, off at once after it");
    Check(h.Track(6).States.Lines[PartStateHistory.KeyOf(60, 4, StateChannel.Look)].Count <= 4, "a shroud's life is a few corners");
    var again = NewRing();
    Check(again.Load(h.Save(50, 1 << 20, out _), 50, out _) && again.LoadNote == null && Shown(again, 10) && !Shown(again, 40), "and comes back from a save");
}

/* A fairing base's truss shows only with something on its interstage nodes, and a module that reverses it hides then instead. */
{
    Check(StructureLook.IsShown(true, false, false, true, false) && !StructureLook.IsShown(true, false, false, false, false),
        "a truss shows with a part on one of its nodes, and not on a base with nothing there");
    Check(!StructureLook.IsShown(false, false, false, true, false), "made invisible, it stays off whatever is attached");
    Check(StructureLook.IsShown(true, true, true, false, false) && !StructureLook.IsShown(true, true, false, true, false),
        "one spawned by hand follows whether it is spawned, not its nodes");
    Check(StructureLook.IsShown(true, false, false, false, true) && !StructureLook.IsShown(true, false, false, true, true),
        "and a reversed one shows while nothing is attached");
    Check(StructureLook.IsShown(StructureLook.Of(true)) && !StructureLook.IsShown(StructureLook.Of(false)), "its recorded look reads back the same");
}

/* A lamp is kept as on or off, with its colour and the turn of its head, and a save brings back each as it was. */
{
    Check(LightLook.IsOn(LightLook.Of(true)) && !LightLook.IsOn(LightLook.Of(false)), "on and off read back the same");
    float r = 0, g = 0, b = 0;
    LightLook.Colour(ref r, ref g, ref b);
    Check(r == LightLook.DefaultChannel && g == r && b == r, "a lamp set to black lights in the default colour");
    r = 1.5f; g = float.NaN; b = 0.25f;
    LightLook.Colour(ref r, ref g, ref b);
    Check(r == 1f && g == LightLook.DefaultChannel && b == 0.25f, "a channel past 1 is 1, and one that cannot be read is the default");
    LightLook.Axis("Z", 30f, out float x, out float y, out float z);
    Check(x == 0 && y == 0 && z == 30f, "a head turns about the axis its name gives");
    LightLook.Axis("y-", 20f, out x, out y, out z);
    Check(x == 0 && y == -20f && z == 0, "and the other way with a minus after it, whatever the letter's case");
    LightLook.Axis("", 20f, out x, out y, out z);
    Check(x == 0 && y == 0 && z == 0, "and not at all without one");

    /* Switched on at 10 and off at 40, its colour changed to red at 20. */
    var r0 = new DVec3(700000, 0, 0); var v0 = new DVec3(0, 2246, 0);
    var h = NewRing();
    h.Sample(7, State(0, Kerbin, r0, v0), true, true);
    h.SetComposition(7, 0, Parts(70, 1), 0, 0, 0);
    for (int i = 0; i <= 200; i++)
    {
        double ut = 0.1 + i * 0.25;
        h.ObservePartState(7, 70, 2, StateChannel.Look, LightLook.Of(ut >= 10 && ut < 40), true, ut);
        h.ObservePartState(7, 70, 2, StateChannel.LightG, ut < 20 ? 0.875f : 0f, true, ut);
        h.ObservePartState(7, 70, 2, StateChannel.LightTurn, 45f, true, ut);
    }
    bool Lit(LightHistory ring, double ut) => ring.TryPartStateAt(70, 2, StateChannel.Look, ut, out float look) && LightLook.IsOn(look);
    float Green(LightHistory ring, double ut) => ring.TryPartStateAt(70, 2, StateChannel.LightG, ut, out float v) ? v : -1f;
    Check(!Lit(h, 5) && Lit(h, 15) && Lit(h, 39.8) && !Lit(h, 40.2), "on from the switch to the switch off");
    Check(Green(h, 15) == 0.875f && Green(h, 25) == 0f, "in the colour it had at each instant");
    Check(h.TryPartStateAt(70, 2, StateChannel.LightTurn, 30, out float turn) && turn == 45f, "with its head turned past 1 degree kept as it is");
    var again = NewRing();
    Check(again.Load(h.Save(50, 1 << 20, out _), 50, out _) && again.LoadNote == null && Lit(again, 15) && !Lit(again, 45) && Green(again, 25) == 0f,
        "and all of it comes back from a save");
}

/* A robotic hinge's moving half is kept where it stood, turned between readings as it swung, and a save brings it back. */
{
    /* Swung from -60 to +60 degrees about x between 10 and 20, read four times a second. */
    var r0 = new DVec3(700000, 0, 0); var v0 = new DVec3(0, 2246, 0);
    var h = NewRing();
    h.Sample(7, State(0, Kerbin, r0, v0), true, true);
    h.SetComposition(7, 0, Parts(70, 1), 0, 0, 0);
    double Angle(double ut) => ut < 10 ? -60 : ut > 20 ? 60 : -60 + 12 * (ut - 10);
    for (int i = 0; i <= 160; i++)
    {
        double ut = 0.1 + i * 0.25;
        double half = Angle(ut) * Math.PI / 360;
        ClampLook.Recorded((float)Math.Sin(half), 0f, 0f, (float)Math.Cos(half), out float x, out float y, out float z);
        h.ObservePartState(7, 70, 3, StateChannel.MovingX, 0f, false, ut);
        h.ObservePartState(7, 70, 3, StateChannel.MovingY, 0f, false, ut);
        h.ObservePartState(7, 70, 3, StateChannel.MovingZ, 0f, false, ut);
        h.ObservePartState(7, 70, 3, StateChannel.MovingTurnX, x, false, ut);
        h.ObservePartState(7, 70, 3, StateChannel.MovingTurnY, y, false, ut);
        h.ObservePartState(7, 70, 3, StateChannel.MovingTurnZ, z, false, ut);
    }
    double Degrees(LightHistory ring, double ut)
    {
        if (!ring.TryPartStateAt(70, 3, StateChannel.MovingTurnX, ut, out float x) || !ring.TryPartStateAt(70, 3, StateChannel.MovingTurnY, ut, out float y)
            || !ring.TryPartStateAt(70, 3, StateChannel.MovingTurnZ, ut, out float z) || !ClampLook.TryTurn(ref x, ref y, ref z, out float w)) return double.NaN;
        return 2 * Math.Atan2(x, w) * 180 / Math.PI;
    }
    Check(Math.Abs(Degrees(h, 5) + 60) < 0.5 && Math.Abs(Degrees(h, 30) - 60) < 0.5, "a hinge reads its angle before and after it swings, a negative turn included");
    Check(Math.Abs(Degrees(h, 15.1) - Angle(15.1)) < 0.5, "and its angle along the swing, within half a degree");
    var again = NewRing();
    Check(again.Load(h.Save(45, 1 << 20, out _), 45, out _) && again.LoadNote == null && Math.Abs(Degrees(again, 15.1) - Angle(15.1)) < 0.5,
        "and comes back from a save");
}

/*
 * Two craft 23 m apart in a low Mun orbit, each moved by fixed physics steps
 * that leave their conics by about a metre over minutes, alike for both, as
 * the game moves craft in physics range. Entries taken apart let the record of
 * one beside the other differ by up to the position tolerance; taken together
 * (SampleTogether) they keep within a few centimetres.
 */
{
    double Worst(bool together)
    {
        var h = NewRing();
        double r0 = 222000, speed = Math.Sqrt(MuMun / r0) * 1.0004;
        var a = new DVec3(r0, 0, 0); var va = new DVec3(0, speed, 0);
        var b = new DVec3(r0, 0, 23); var vb = new DVec3(0, speed, -0.0004);
        double ut = 1000, step = 0.02;
        var truth = new List<(double ut, DVec3 rel)>();
        /* A slight pull both share, standing in for the game's own drift from the conic: about a metre over the run. */
        DVec3 Gravity(DVec3 r) => r * (-MuMun / Math.Pow(r.Magnitude, 3)) + new DVec3(0, 1.2e-5, 0);
        for (int i = 0; i <= 400 / step; i++, ut += step)
        {
            /* Semi-implicit Euler, the kind of step that drifts from the conic. */
            if (i > 0)
            {
                va = va + Gravity(a) * step; a = a + va * step;
                vb = vb + Gravity(b) * step; b = b + vb * step;
            }
            if (i % 5 != 0) continue;
            var sa = State(ut, Mun, a, va); var sb = State(ut, Mun, b, vb);
            bool took = h.Sample(1, sa, true, false) | h.Sample(2, sb, true, false);
            /* One craft takes an entry of its own, as a change of its parts gives it. */
            if (i == 10000) { h.PartsChanged(LightHistory.CraftKey(1), sa); took = true; }
            if (together && took) { h.SampleTogether(LightHistory.CraftKey(1), sa); h.SampleTogether(LightHistory.CraftKey(2), sb); }
            if (i % 50 == 0) truth.Add((ut, b - a));
        }
        double worst = 0;
        foreach (var (t, rel) in truth)
        {
            if (!h.TryStateAt(1, t, out var ra) || !h.TryStateAt(2, t, out var rb)) return double.NaN;
            worst = Math.Max(worst, ((rb.Position - ra.Position) - rel).Magnitude);
        }
        return worst;
    }
    double apart = Worst(false), joint = Worst(true);
    Console.WriteLine($"     two craft side by side over 400 s: worst separation error {apart:F3} m with entries apart, {joint:F3} m with entries together");
    Check(apart > 0.2, "craft side by side, one of which takes an entry of its own, drift apart in the record by a good part of the tolerance");
    Check(joint < 0.06, "taken together, the record keeps one beside the other within a few centimetres");
}

/* A procedural fairing's shell is kept with its shape, every section of it, until its panels go, and a save brings it back. */
{
    var r0 = new DVec3(700000, 0, 0); var v0 = new DVec3(0, 2246, 0);
    var h = NewRing();
    h.Sample(7, State(0, Kerbin, r0, v0), true, true);
    h.SetComposition(7, 0, Parts(71, 1), 0, 0, 0);
    float[] heights = { 0.3f, 2.1f, 5.4f, 7.25f }, radii = { 1.25f, 1.6f, 1.6f, 0.375f };
    for (int i = 0; i <= 160; i++)
    {
        double ut = 0.1 + i * 0.25;
        bool standing = ut < 20;
        int count = standing ? heights.Length : 0;
        h.ObservePartState(7, 71, 2, StateChannel.Look, FairingLook.Of(true, count), true, ut);
        if (count < 2) continue;
        h.ObservePartState(7, 71, 2, StateChannel.FairingSides, 3f, true, ut);
        h.ObservePartState(7, 71, 2, StateChannel.FairingSections, count, true, ut);
        for (int s = 0; s < count; s++)
        {
            h.ObservePartState(7, 71, 2, FairingLook.Height(s), heights[s], true, ut);
            h.ObservePartState(7, 71, 2, FairingLook.Radius(s), radii[s], true, ut);
        }
    }
    bool Shape(LightHistory ring, double ut)
    {
        if (!ring.TryPartStateAt(71, 2, StateChannel.FairingSections, ut, out float n) || n != heights.Length) return false;
        if (!ring.TryPartStateAt(71, 2, StateChannel.FairingSides, ut, out float sides) || sides != 3f) return false;
        for (int s = 0; s < heights.Length; s++)
            if (!ring.TryPartStateAt(71, 2, FairingLook.Height(s), ut, out float hs) || hs != heights[s]
                || !ring.TryPartStateAt(71, 2, FairingLook.Radius(s), ut, out float rs) || rs != radii[s]) return false;
        return true;
    }
    bool Stands(LightHistory ring, double ut) => ring.TryPartStateAt(71, 2, StateChannel.Look, ut, out float look) && FairingLook.IsStanding(look);
    Check(Stands(h, 10) && Shape(h, 10), "a fairing stands with every section's height and radius as built");
    Check(!Stands(h, 30), "and is gone once its panels go");
    Check(FairingLook.Of(true, 1) == FairingLook.Jettisoned && FairingLook.Kept(40) == FairingLook.MaxSections
        && (int)FairingLook.Radius(FairingLook.MaxSections - 1) < 256,
        "a shell of one section is not drawn, and the most sections kept fit in a channel");
    var again = NewRing();
    Check(again.Load(h.Save(45, 1 << 20, out _), 45, out _) && again.LoadNote == null && Stands(again, 10) && Shape(again, 10) && !Stands(again, 30),
        "and all of it comes back from a save");
}

/* A launch clamp stands its tower on the ground: the stretch and the turn the game gave it are kept, and its arm is held until it lets go. */
{
    Check(ClampLook.ScaleOf(12.5f, 2.5f) == 5f && ClampLook.ScaleOf(3f, 0f) == 1f && ClampLook.ScaleOf(3f, -1f) == 1f
        && ClampLook.ScaleOf(3f, float.PositiveInfinity) == 1f && ClampLook.ScaleOf(float.NaN, 2f) == 1f,
        "the girder stretches by the height over its unstretched length, and not at all when that length is unknown");
    Check(ClampLook.Of(true, 0.7f) == ClampLook.Held && ClampLook.Of(false, 0.4f) == 0.4f && ClampLook.Of(false, 3f) == 1f
        && ClampLook.Of(false, -1f) == 0f && ClampLook.Of(false, float.NaN) == ClampLook.Held,
        "the arm's clip is held at its start while the clamp holds a craft, and runs to its end once it lets go");

    bool Same(float x, float y, float z, float w)
    {
        ClampLook.Recorded(x, y, z, w, out float rx, out float ry, out float rz);
        if (!ClampLook.TryTurn(ref rx, ref ry, ref rz, out float rw)) return false;
        float dot = Math.Abs(rx * x + ry * y + rz * z + rw * w);
        return rw >= 0 && Math.Abs(dot - 1) < 1e-5;
    }
    float h = (float)Math.Sqrt(0.5);
    Check(Same(0, 0, 0, 1) && Same(0, h, 0, h) && Same(0, -h, 0, -h) && Same(0.5f, -0.5f, 0.5f, -0.5f) && Same(1, 0, 0, 0)
        && Same(0.1825742f, 0.3651484f, 0.5477226f, -0.7302967f),
        "a tower's turn comes back from its three recorded numbers, whichever sign the game gave it");
    float bx = 0.8f, by = 0.8f, bz = 0f;
    float nx = 0.6f, ny = 0.8f, nz = 0.00001f;
    Check(!ClampLook.TryTurn(ref bx, ref by, ref bz, out _) && ClampLook.TryTurn(ref nx, ref ny, ref nz, out float nw) && nw == 0
        && Math.Abs(nx * nx + ny * ny + nz * nz - 1) < 1e-6,
        "three numbers too long for a turn are none, and one a rounding long is a half turn");

    Check(ClampLook.TryParseTurn("-0.0218096674,0.706770182,0.0218096674,0.706770182", out float tx, out float ty, out float tz, out float tw)
        && Math.Abs(tx + 0.0218096674f) < 1e-7 && Math.Abs(ty - 0.706770182f) < 1e-7 && Math.Abs(tz - 0.0218096674f) < 1e-7 && Math.Abs(tw - 0.706770182f) < 1e-7,
        "a saved tower's turn is read as KSPUtil.WriteQuaternion writes it");
    bool noTurn = true;
    foreach (string bad in new[] { null, "", "0,0,1", "0,0,0,1,0", "0,NaN,0,1", "0,0,Infinity,1", "a,b,c,d" })
        noTurn &= !ClampLook.TryParseTurn(bad, out float px, out float py, out float pz, out float pw) && px == 0 && py == 0 && pz == 0 && pw == 1;
    Check(noTurn, "a missing, short, long, not finite or garbled turn is the identity, and throws nothing");

    /* Four looks a second from the pad: held until 30, then let go over a second. */
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var ring = NewRing();
    ring.Sample(7, State(0, Kerbin, r, v), true, true);
    ring.SetComposition(7, 0, Parts(70, 2), 0, 0, 0);
    ClampLook.Recorded(0.1825742f, 0.3651484f, 0.5477226f, -0.7302967f, out float cx, out float cy, out float cz);
    for (int i = 0; i <= 160; i++)
    {
        double ut = 0.1 + i * 0.25;
        bool holding = ut < 30;
        ring.ObservePartState(7, 70, 2, StateChannel.Look, ClampLook.Of(holding, (float)(ut - 30)), holding, ut);
        ring.ObservePartState(7, 70, 2, StateChannel.ClampHeight, 14.375f, true, ut);
        ring.ObservePartState(7, 70, 2, StateChannel.ClampTurnX, cx, true, ut);
        ring.ObservePartState(7, 70, 2, StateChannel.ClampTurnY, cy, true, ut);
        ring.ObservePartState(7, 70, 2, StateChannel.ClampTurnZ, cz, true, ut);
    }
    bool Standing(LightHistory hr, double ut) =>
        hr.TryPartStateAt(70, 2, StateChannel.ClampHeight, ut, out float height) && height == 14.375f
        && hr.TryPartStateAt(70, 2, StateChannel.ClampTurnX, ut, out float x) && x == cx
        && hr.TryPartStateAt(70, 2, StateChannel.ClampTurnY, ut, out float y) && y == cy
        && hr.TryPartStateAt(70, 2, StateChannel.ClampTurnZ, ut, out float z) && z == cz;
    float Arm(LightHistory hr, double ut) => hr.TryPartStateAt(70, 2, StateChannel.Look, ut, out float look) ? look : float.NaN;
    var lines = ring.Track(7).States.Lines;
    Check(Standing(ring, 0) && Standing(ring, 20) && Standing(ring, 40)
        && lines[PartStateHistory.KeyOf(70, 2, StateChannel.ClampHeight)].Count <= 2 && lines[PartStateHistory.KeyOf(70, 2, StateChannel.ClampTurnY)].Count <= 2,
        "a tower that never moves reads the same from start to end, from a corner or two a channel");
    Check(Arm(ring, 10) == ClampLook.Held && Arm(ring, 29.8) == ClampLook.Held && Arm(ring, 30.5) > 0.3f && Arm(ring, 30.5) < 0.7f && Arm(ring, 35) == 1f,
        "the arm stays shut while it holds, and opens over its clip once let go");
    var again = NewRing();
    Check(again.Load(ring.Save(40, 1 << 20, out _), 40, out _) && again.LoadNote == null && Standing(again, 10) && Arm(again, 10) == ClampLook.Held && Arm(again, 35) == 1f,
        "and comes back from a save");
}

/* A stretched clamp's girder sizes its craft from the record alone, so the cull and the stand-in bounds reach its foot without a model. */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var ring = NewRing();
    ring.Sample(9, State(0, Kerbin, r, v), true, true);
    ring.SetComposition(9, 0, Parts(90, 4), 0, 3, 0);
    var t = ring.Track(9);
    Check(t.Compositions[0].SizeM == 4 && t.MaxSizeM == 4, "before its stretch is known a clamp is as big as its model");
    ring.ObservePartState(9, 93, 2, StateChannel.ClampHeight, 15f, true, 1);
    var first = t.Compositions[0];
    Check(first.SizeM == 19 && t.MaxSizeM == 19 && first.RadiusOf(first.Parts[3]) == 16 && first.RadiusOf(first.Parts[0]) == 1,
        "its girder's height adds to that part's reach and the craft's size, and to no other part");
    ring.ObservePartState(9, 93, 2, StateChannel.ClampHeight, 15f, true, 2);
    ring.MoveCom(9, 3, 0, 2.5f, 0);
    Check(t.Compositions.Count == 2 && t.Compositions[1].SizeM == 19.5f && t.MaxSizeM == 19.5f, "a record after it keeps the reach");
    ring.SetComposition(9, 5, Parts(90, 3), 0, 2, 0);
    Check(t.Compositions[2].SizeM == 3 && t.MaxSizeM == 19.5f, "once the clamp is gone the craft is its own size again, and the earliest records stay as big");
    var again = NewRing();
    Check(again.Load(ring.Save(10, 1 << 20, out _), 10, out _) && again.LoadNote == null && again.Track(9).Compositions[0].SizeM == 19
        && again.Track(9).MaxSizeM == 19.5f && again.Track(9).Compositions[0].RadiusOf(again.Track(9).Compositions[0].Parts[3]) == 16,
        "and comes back from a save");
}

/* An engine's heat glow follows FXModuleAnimateThrottle's lagging state: a slow climb while it burns and a slow fade after, kept closely from few corners. */
{
    /* The module's own step: Lerp(state, throttle, responseSpeed 0.001 * 25 * fixedDeltaTime 0.02) each physics tick, the throttle full from 10 to 40. */
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var ring = NewRing();
    ring.Sample(8, State(0, Kerbin, r, v), true, true);
    ring.SetComposition(8, 0, Parts(80, 2), 0, 0, 0);
    var truth = new List<(double Ut, float Glow)>();
    float glow = 0;
    for (int tick = 0; tick <= 4000; tick++)
    {
        double ut = tick * 0.02;
        float throttle = ut >= 10 && ut < 40 ? 1f : 0f;
        glow += (throttle - glow) * (0.001f * 25f * 0.02f);
        if (glow < 5e-5f && throttle < glow) glow = 0;
        truth.Add((ut, glow));
        if (tick % 12 == 0) ring.ObservePartState(8, 80, 5, StateChannel.Look, glow, tick == 0, ut);
    }
    double worst = 0;
    foreach (var (ut, g) in truth)
        if (ut <= 79.8 && ring.TryPartStateAt(80, 5, StateChannel.Look, ut, out float read)) worst = Math.Max(worst, Math.Abs(read - g));
    int corners = ring.Track(8).States.Lines[PartStateHistory.KeyOf(80, 5, StateChannel.Look)].Count;
    Console.WriteLine($"     heat glow over 80 s: {corners} corners, read error {worst:F4}");
    Check(worst < 0.01 && corners < 60, "a nozzle's glow reads within a hundredth of the module's own, from few corners");
    var again = NewRing();
    Check(again.Load(ring.Save(80, 1 << 20, out _), 80, out _) && again.LoadNote == null
        && again.TryPartStateAt(80, 5, StateChannel.Look, 40, out float at40) && ring.TryPartStateAt(80, 5, StateChannel.Look, 40, out float was40) && at40 == was40 && at40 > 0.2f,
        "and comes back from a save");
}

/* ---- Where a camera pointed, once its craft is gone ---- */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var h = NewRing();
    var cam = new object();
    h.Sample(1, State(0, Kerbin, r, v), true, true);
    h.SetComposition(1, 0, Parts(1, 1), 0, 0, 0);
    for (int i = 0; i <= 1000; i++) h.Aims.Observe(77, cam, i * 0.1, i * 0.03f, 0, 60);
    h.Destroyed(1, 100.05, h.Generation);
    h.Aims.EndAt(77, 100.05);
    Check(h.Aims.TryAimAt(77, 100.05, out var last) && Math.Abs(last.Yaw - 30) < 0.1 && !h.Aims.TryAimAt(77, 100.06, out _), "a camera's aim reads up to the instant its part went, past its last sample, and not after");
    var again = NewRing();
    bool ok = again.Load(h.Save(120, 1 << 20, out _), 120, out _) && again.LoadNote == null;
    for (double ut = 0; ut <= 100.05; ut += 0.05) ok &= again.Aims.TryAimAt(77, ut, out var b) && h.Aims.TryAimAt(77, ut, out var a) && a.Yaw == b.Yaw && again.TryStateAt(1, ut, out _);
    Check(ok, "and does after a save and a load, as the craft's states do");
    again.Sample(2, State(99 + again.HorizonS, Kerbin, r, v), true, true);
    again.Trim(99 + again.HorizonS);
    Check(again.Aims.TryAimAt(77, 100, out _) && again.TryStateAt(1, 100, out _), "both last to the end of the horizon");
}

/* ---- A camera away over a save and a load ---- */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var h = NewRing();
    var cam = new object();
    h.Sample(1, State(0, Kerbin, r, v), true, true);
    h.SetComposition(1, 0, Parts(1, 1), 0, 0, 0);
    for (int i = 0; i <= 100; i++) h.Aims.Observe(78, cam, i * 0.1, 25, -4, 30);
    h.Aims.End(78, cam);
    var again = NewRing();
    bool loaded = again.Load(h.Save(20, 1 << 20, out _), 20, out _) && again.LoadNote == null;
    var rebuilt = new object();
    again.Aims.Observe(78, rebuilt, 30, 0, 0, 60);
    again.Aims.Observe(78, rebuilt, 31, 40, 0, 60);
    Check(loaded && again.Aims.TryAimAt(78, 25, out var gap) && gap.Yaw == 25 && gap.Pitch == -4 && gap.Fov == 30,
        "the aim held while its camera was away lasts through a save and a load");
    Check(again.Aims.TryAimAt(78, 30, out var back) && back.Yaw == 0 && back.Fov == 60, "and the camera built after the load starts the new aim");
}

/* ---- A camera away over a quickload the ring still holds ---- */
{
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var h = NewRing();
    var cam = new object();
    h.Sample(1, State(0, Kerbin, r, v), true, true);
    h.SetComposition(1, 0, Parts(1, 1), 0, 0, 0);
    for (int i = 0; i <= 100; i++) h.Aims.Observe(79, cam, i * 0.1, 60, 0, 60);
    h.Aims.End(79, cam);
    h.Sample(1, State(40, Kerbin, r, v), true, true);
    h.Rewind(20);
    Check(h.Aims.TryAimAt(79, 15, out var held) && held.Yaw == 60 && held.Fov == 60 && h.Aims.TryAimAt(79, 20, out held) && held.Yaw == 60,
        "the aim held while its camera was away lasts through going back to a save the ring still holds");
    h.Aims.Observe(79, new object(), 20.02, 0, 0, 70);
    Check(h.Aims.TryAimAt(79, 19, out held) && held.Yaw == 60 && h.Aims.TryAimAt(79, 21, out var back) && back.Yaw == 0 && back.Fov == 70,
        "and the camera built after it takes over at its first aim");
}

/* ---- A parachute's look, and the way its canopy faces ---- */
{
    Check(ChuteLook.Of(ChuteLook.StateStowed, 0) == ChuteLook.Stowed && ChuteLook.Of(ChuteLook.StateArmed, 0) == ChuteLook.Stowed
        && ChuteLook.Of(ChuteLook.StateStreamer, 0) == 0 && ChuteLook.Of(ChuteLook.StateStreamer, 1) == ChuteLook.Streamer
        && ChuteLook.Of(ChuteLook.StateOpen, 0) == ChuteLook.Streamer && ChuteLook.Of(ChuteLook.StateOpen, 1) == 1
        && ChuteLook.Of(ChuteLook.StateCut, 0.3f) == PartStateHistory.Broken && ChuteLook.Of(ChuteLook.StateOpen, float.NaN) == ChuteLook.Streamer
        && ChuteLook.Of(ChuteLook.StateStreamer, 7) == ChuteLook.Streamer,
        "stowed and armed are one look, the streamer opens to half way, the canopy the rest, and cut is gone");
    Check(ChuteLook.CapShown(ChuteLook.Stowed) && !ChuteLook.CanopyShown(ChuteLook.Stowed) && !ChuteLook.CapShown(0) && ChuteLook.CanopyShown(0)
        && ChuteLook.CanopyShown(1) && !ChuteLook.CanopyShown(ChuteLook.Cut) && !ChuteLook.CapShown(ChuteLook.Cut),
        "the cap is on only while stowed, the canopy out only while open");
    Check(!ChuteLook.Opening(0.25f, out float streamer) && streamer == 0.5f && !ChuteLook.Opening(0.5f, out float done) && done == 1
        && ChuteLook.Opening(0.75f, out float canopy) && canopy == 0.5f, "each stage plays its own clip");
    Check(ChuteLook.MostSpread(7, 3) == 21 && ChuteLook.MostSpread(7, 10) == 45 && ChuteLook.MostSpread(7, 0) == 0 && ChuteLook.MostSpread(float.NaN, 3) == 0,
        "a group leans by its setting times its size, at most 45 degrees");
    Check(ChuteLook.Spread(21, 0.2f) == 7 && ChuteLook.Spread(21, 0.5f) == 7 && Near(ChuteLook.Spread(21, 0.75f), 10.5, 1e-5) && ChuteLook.Spread(21, 1) == 21
        && ChuteLook.Spread(21, ChuteLook.Stowed) == 0 && ChuteLook.Spread(21, ChuteLook.Cut) == 0 && ChuteLook.Spread(0, 1) == 0,
        "a third of the lean as a streamer, growing to all of it as the canopy opens");

    var spin = new DVec3(0, 0, 2 * Math.PI / 21549.425);
    var pos = new DVec3(600000 + 2000, 0, 0);
    var ground = DVec3.Cross(spin, pos);
    var still = new DVec3(0, 0, 0);
    Check(!ChuteLook.TryAirflow(pos, ground, spin, DQuat.Identity, spin, still, out _)
        && !ChuteLook.TryAirflow(pos, ground, spin, DQuat.Identity, spin, new DVec3(0, 5, 0), out _),
        "a craft turning with the ground has no airflow, at its centre or anywhere on it");
    Check(ChuteLook.TryAirflow(pos, ground + new DVec3(-8, 0, 0), spin, DQuat.Identity, spin, still, out var down) && Near(down.X, -1, 1e-9) && Near(down.Y, 0, 1e-9),
        "one falling straight down moves through the air straight down, whatever the ground's speed under it");
    var tipped = DQuat.FromRotationVector(new DVec3(0, 0, Math.PI / 2));
    Check(ChuteLook.TryAirflow(pos, ground + new DVec3(-8, 0, 0), spin, tipped, spin, still, out var inCraft) && (tipped.Rotate(inCraft) - down).Magnitude < 1e-9 && Near(inCraft.Y, 1, 1e-9),
        "and the airflow is given in the craft's own axes, so it turns with the craft drawn");
    Check(ChuteLook.TryAirflow(pos, ground + new DVec3(-6, 8, 0), spin, DQuat.Identity, spin, still, out var slant) && Near(slant.X, -0.6, 1e-9) && Near(slant.Y, 0.8, 1e-9),
        "drifting sideways as it falls slants the airflow");
    /* Falling at 14 m/s along -X, swinging at 0.2 rad/s about Z: a chute 5 m above the centre of mass along +X swings sideways at 1 m/s. */
    var swing = spin + new DVec3(0, 0, 0.2);
    Check(ChuteLook.TryAirflow(pos, ground + new DVec3(-14, 0, 0), spin, DQuat.Identity, swing, new DVec3(5, 0, 0), out var swung)
        && Near(swung.X, -14 / Math.Sqrt(197), 1e-9) && Near(swung.Y, 1 / Math.Sqrt(197), 1e-9),
        "a chute away from the centre of mass meets the air its part moves through, swing and all");
    Check(ChuteLook.TryAirflow(pos, ground + new DVec3(-14, 0, 0), spin, tipped, spin + tipped.Rotate(new DVec3(0, 0, 0.2)), new DVec3(0, -5, 0), out var swungInCraft)
        && (tipped.Rotate(swungInCraft) - swung).Magnitude < 1e-9,
        "the chute's place is taken in the craft's own axes");
    Check(ChuteLook.TryAirflow(pos, ground + new DVec3(-14, 0, 0), spin, DQuat.Identity, spin, new DVec3(5, 0, 0), out var steady) && Near(steady.X, -1, 1e-9),
        "a craft that only turns with the ground meets the same air at every part");
    Check(!ChuteLook.TryAirflow(pos, new DVec3(double.NaN, 0, 0), spin, DQuat.Identity, spin, still, out _), "a state that is not a number turns nothing");

    /*
     * A Deck run's touchdown under a chute, as recorded: falling at 9.5 m/s,
     * a bounce to 1.3 m/s up, and down again until still, drifting 0.3 m/s
     * sideways. The airflow turns right round twice in a quarter second; the
     * game turns a canopy at no more than 90 degrees a second, so it never
     * swings across.
     */
    {
        double[] vUp = { -9.52, -7.36, -5.19, -3.03, -0.87, 1.29, 1.10, 0.90, 0.70, 0.51, 0.31, 0.11, -0.08, -0.28, -0.47, -0.67, -0.53, -0.40, -0.27, -0.13, 0 };
        const double T0 = 1000, PhysicsTick = 0.02;
        var bounce = NewRing();
        var up = new DVec3(1, 0, 0);
        var drift = new DVec3(0, 0.3, 0);
        var at = new DVec3(600010, 0, 0);
        double Speed(double t) => t < T0 ? vUp[0] : vUp[Math.Min(vUp.Length - 1, (int)Math.Round((t - T0) / PhysicsTick))];
        for (double t = T0 - 4; t <= T0 + 1 + 1e-9; t += PhysicsTick)
        {
            double rise = Speed(t);
            var vel = up * rise + (rise == 0 ? new DVec3(0, 0, 0) : drift);
            bounce.Record(LightHistory.CraftKey(9), State(t, Kerbin, at, vel), HistoryReason.Departure);
            at = at + vel * PhysicsTick;
        }
        var noSpin = new DVec3(0, 0, 0);
        bool flips = bounce.TryMotionAt(9, T0 + 0.14, out var rising)
            && ChuteLook.TryAirflow(rising.Position, rising.Velocity, noSpin, rising.Attitude, rising.AngularVelocity, still, out var upward) && upward.X > 0.9;
        double worst = 0, fastest = 0;
        bool always = true, repeat = true;
        var before = default(DVec3);
        for (double t = T0 - 0.2; t <= T0 + 0.6; t += PhysicsTick)
        {
            if (!ChuteLook.TryCanopyFacing(bounce, 9, t, noSpin, still, out var facing)) { always = false; continue; }
            double Angle(DVec3 a, DVec3 b) => Math.Acos(Math.Max(-1, Math.Min(1, DVec3.Dot(a, b)))) * 180 / Math.PI;
            worst = Math.Max(worst, Angle(facing, up * -1));
            if (t > T0 - 0.2) fastest = Math.Max(fastest, Angle(facing, before) / PhysicsTick);
            before = facing;
            repeat &= ChuteLook.TryCanopyFacing(bounce, 9, t, noSpin, still, out var again) && again.Equals(facing);
        }
        Check(flips && always && repeat && worst < 60 && fastest <= ChuteLook.TurnDegPerS + 1,
            $"through a bounce the canopy turns no faster than the game turns it ({fastest:F0} deg/s), leans with the drift but never swings across ({worst:F1} degrees off at most), and an instant reads the same each time");
        Check(ChuteLook.TurnToward(up, up * -1, Math.PI / 2).Magnitude > 0.999 && Math.Abs(DVec3.Dot(ChuteLook.TurnToward(up, up * -1, Math.PI / 2), up)) < 1e-9,
            "a canopy turned straight back goes a quarter turn round, not nowhere");
    }

    /*
     * A loaded craft's recorded places can step back and forth by a tick of
     * the ground's turn, 3.5 m at Kerbin's surface, while its recorded
     * velocities hold steady: the slope of the path then swings by tens of
     * m/s, and the airflow has to come from the velocities themselves.
     */
    var jitter = NewRing();
    var fallFrom = new DVec3(602000, 0, 0);
    var fall = new DVec3(-110, 0, 175);
    var step = new DVec3(0, 0, 3.5);
    for (int i = 0; i <= 40; i++)
    {
        double ut = i * 0.1;
        jitter.Sample(6, State(ut, Kerbin, fallFrom + fall * ut + (i % 2 == 0 ? step : step * -1), fall), true, true);
    }
    double worstSlope = 0, worstMotion = 0;
    for (double ut = 0.55; ut < 3.5; ut += 0.1)
    {
        jitter.TryStateAt(6, ut, out var slope);
        jitter.TryMotionAt(6, ut, out var motion);
        worstSlope = Math.Max(worstSlope, (slope.Velocity - fall).Magnitude);
        worstMotion = Math.Max(worstMotion, (motion.Velocity - fall).Magnitude);
    }
    Check(worstSlope > 20 && worstMotion < 0.5,
        $"a motion read keeps to the recorded velocities ({worstMotion:F2} m/s off) where the path's slope swings {worstSlope:F0} m/s");

    /* Armed at 10, streamer out at 20 for 2 s, canopy at 30 over 6 s, cut on landing at 60, repacked at 70. */
    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var h = NewRing();
    h.Sample(5, State(0, Kerbin, r, v), true, true);
    h.SetComposition(5, 0, Parts(50, 2), 0, 0, 0);
    float At(double ut) =>
        ut < 10 ? ChuteLook.Of(ChuteLook.StateStowed, 0) : ut < 20 ? ChuteLook.Of(ChuteLook.StateArmed, 0)
        : ut < 30 ? ChuteLook.Of(ChuteLook.StateStreamer, (float)Math.Min(1, (ut - 20) / 2)) : ut < 60 ? ChuteLook.Of(ChuteLook.StateOpen, (float)Math.Min(1, (ut - 30) / 6))
        : ut < 70 ? ChuteLook.Cut : ChuteLook.Stowed;
    for (int i = 0; i <= 320; i++)
    {
        double ut = 0.1 + i * 0.25;
        h.ObservePartState(5, 50, 3, StateChannel.Look, At(ut), i == 0, ut);
        if (ChuteLook.CanopyShown(At(ut))) h.ObservePartState(5, 50, 3, StateChannel.ChuteSpread, i < 120 ? 21 : 7, true, ut);
    }
    double Read(LightHistory ring, StateChannel channel, double ut)
    {
        double from = double.NegativeInfinity, until = double.PositiveInfinity;
        var states = ring.TrackFor(5, ut)?.States;
        return states != null && states.TryRead(50, 3, channel, ut, out float value, ref from, ref until) ? Math.Round(value, 3) : double.NaN;
    }
    Check(Read(h, StateChannel.Look, 20.0999) == ChuteLook.Stowed && Read(h, StateChannel.Look, 20.1) > 0 && Read(h, StateChannel.Look, 21.1) == 0.275,
        "the streamer comes out at once rather than easing out of the packed chute, then opens along its clip");
    Check(Read(h, StateChannel.Look, 29) == 0.5 && Read(h, StateChannel.Look, 33.1) == 0.758 && Read(h, StateChannel.Look, 50) == 1,
        "the streamer waits fully out, then the canopy opens along its own clip to fully open");
    Check(Read(h, StateChannel.Look, 59.9) == 1 && Read(h, StateChannel.Look, 60.1) == ChuteLook.Cut && Read(h, StateChannel.Look, 70.1) == ChuteLook.Stowed,
        "cut is gone at once, and a repack is packed at once");
    var lines = h.Track(5).States.Lines;
    int corners = lines[PartStateHistory.KeyOf(50, 3, StateChannel.Look)].Count + lines[PartStateHistory.KeyOf(50, 3, StateChannel.ChuteSpread)].Count;
    Check(corners <= 20 && Read(h, StateChannel.ChuteSpread, 20.1) == 21 && Read(h, StateChannel.ChuteSpread, 55) == 7 && Read(h, StateChannel.ChuteSpread, 5) == 21,
        $"80 s of a chute's life take {corners} corners, the lean recorded only while it is open");

    var back = NewRing();
    bool same = back.Load(h.Save(90, 1 << 20, out _), 90, out string error) && error == null && back.LoadNote == null;
    for (double ut = 0; ut <= 90; ut += 0.05)
    {
        same &= Read(back, StateChannel.Look, ut).Equals(Read(h, StateChannel.Look, ut));
        same &= Read(back, StateChannel.ChuteSpread, ut).Equals(Read(h, StateChannel.ChuteSpread, ut));
    }
    Check(same, "a chute's looks and lean read the same from a save");
    var shipped = NewRing();
    Check(shipped.Load(LightHistory.FromSaveText(OldSave.Text), 200, out string oldError) && oldError == null && shipped.LoadNote == null
        && shipped.TrackFor(1, 150) != null && !shipped.TryPartStateAt(10, 0, StateChannel.ChuteSpread, 150, out _),
        "a save from before parachutes loads, its chutes with no record and so drawn packed");
}

/* A re-entry's glow with heat: recorded only while a part glows, and once more as it cools off. */
{
    Check(PartHeat.Of(300, 798, 7000) == 0 && PartHeat.Of(798, 798, 7000) == 0 && PartHeat.Of(double.NaN, 798, 7000) == 0
        && PartHeat.Of(double.PositiveInfinity, 798, 7000) == 0 && PartHeat.Of(2000, 798, 798) == 0,
        "a part no hotter than where the glow starts, or of no known heat, has none");
    Check(Math.Abs(PartHeat.Of(3899, 798, 7000) - 0.5f) < 1e-6 && PartHeat.Of(9000, 798, 7000) == 1, "halfway along the glow is a half, past its end is all of it");

    var r = new DVec3(700000, 0, 0); var v = new DVec3(0, 2246, 0);
    var h = NewRing();
    h.Sample(12, State(0, Kerbin, r, v), true, true);
    h.SetComposition(12, 0, Parts(120, 3), 0, 0, 0);
    /* The nose heats to 2400 K and back over two minutes; the tail stays at 500 K. */
    double Skin(double ut) => ut < 20 ? 300 : ut < 80 ? 300 + 2100 * Math.Sin((ut - 20) / 60 * Math.PI) : 300;
    long before = h.Bytes;
    var hot = new HashSet<uint>();
    for (int i = 0; i <= 480; i++)
    {
        double ut = 0.1 + i * 0.25;
        foreach (var (part, skin) in new[] { (120u, Skin(ut)), (121u, 500.0) })
        {
            float heat = PartHeat.Of(skin, 798, 7000);
            if (heat > 0) { hot.Add(part); h.ObservePartState(12, part, 0, StateChannel.SkinHeat, heat, i == 0, ut); }
            else if (hot.Remove(part)) h.ObservePartState(12, part, 0, StateChannel.SkinHeat, 0, false, ut);
        }
    }
    var states = h.Track(12).States;
    Check(states.HeatParts.Count == 1 && states.HeatParts.Contains(120) && !states.Lines.ContainsKey(PartStateHistory.KeyOf(121, 0, StateChannel.SkinHeat)),
        "a part that never glows records nothing");
    double worst = 0;
    for (double ut = 21; ut <= 79; ut += 0.1)
    {
        h.TryPartStateAt(120, 0, StateChannel.SkinHeat, ut, out float heat);
        worst = Math.Max(worst, Math.Abs(heat - PartHeat.Of(Skin(ut), 798, 7000)));
    }
    int corners = states.Lines[PartStateHistory.KeyOf(120, 0, StateChannel.SkinHeat)].Count;
    Check(worst < 0.005 && corners <= 60, $"its glow reads back within {worst * 6202:F0} K of its heat, from {corners} corners");
    Check(h.TryPartStateAt(120, 0, StateChannel.SkinHeat, 5, out float early) && early < 0.005f
        && h.TryPartStateAt(120, 0, StateChannel.SkinHeat, 100, out float late) && late == 0,
        "before it glows it reads as its first faint glow, and once it has cooled as cool");
    Console.WriteLine($"     a two-minute re-entry glow: {corners} corners, {h.Bytes - before} bytes");

    var back = NewRing();
    Check(back.Load(h.Save(120, 1 << 20, out _), 120, out string error) && error == null && back.Track(12).States.HeatParts.Contains(120)
        && back.TryPartStateAt(120, 0, StateChannel.SkinHeat, 50, out float saved) && h.TryPartStateAt(120, 0, StateChannel.SkinHeat, 50, out float kept) && saved == kept,
        "a glow comes back from a save, with the part known to glow");
    h.Rewind(10);
    Check(h.Track(12).States.HeatParts.Count == 0, "a rewind to before the glow forgets the part glowed");
}

/* The overheating rim: on at once above the gauge's threshold, red to orange as it heats, off at once below it. */
{
    Check(HeatEdge.Of(1500, 2000, 300, 2000, 0.75f) == 0 && HeatEdge.Of(double.NaN, 2000, 300, 2000, 0.75f) == 0
        && Math.Abs(HeatEdge.Of(1800, 2000, 300, 2000, 0.75f) - 0.9f) < 1e-6 && Math.Abs(HeatEdge.Of(300, 2000, 1700, 2000, 0.75f) - 0.85f) < 1e-6
        && HeatEdge.Of(5000, 2000, 300, 2000, 0.75f) == 1,
        "the rim reads the hotter of skin and inside against their limits, above the threshold only, at most 1");
    HeatEdge.Rim(0.9f, 0.75f, 1, out float r, out float g, out float b, out float a);
    Check(Near(r, (0.8980392 + 0.1019608 * 0.6) * 0.9, 1e-5) && Near(g, 0.694 * 0.6 * 0.9, 1e-5) && b == 0 && Near(a, 0.9, 1e-6),
        "at 1800 K of 2000 the rim is the game's red three fifths of the way to its orange, at nine tenths");
    HeatEdge.Rim(0.76f, 0.75f, 0.5f, out r, out g, out _, out a);
    Check(Near(r, (0.8980392 + 0.1019608 * 0.04) * 0.76, 1e-5) && Near(g, 0.694 * 0.04 * 0.76, 1e-5) && Near(a, 0.38, 1e-6),
        "just over the threshold it is nearly all red, its strength scaled by the highlight brightness");
    HeatEdge.Rim(0, 0.75f, 1, out r, out g, out b, out a);
    Check(r == 0 && g == 0 && b == 0 && a == 0, "no reading is no rim");

    var h = NewRing();
    h.Sample(13, State(0, Kerbin, new DVec3(700000, 0, 0), new DVec3(0, 2246, 0)), true, true);
    h.SetComposition(13, 0, Parts(130, 2), 0, 0, 0);
    /* A part set to 1800 K at UT 10 cools to 1200 K by UT 70, crossing 1500 K at UT 40. */
    double Temp(double ut) => ut < 10 ? 300 : ut < 70 ? 1800 - (ut - 10) * 10 : 300;
    var edged = new HashSet<uint>();
    long before = h.Bytes;
    for (int i = 0; i <= 400; i++)
    {
        double ut = 0.1 + i * 0.25;
        float edge = HeatEdge.Of(Temp(ut), 2000, 300, 2000, 0.75f);
        if (edge > 0)
        {
            bool comes = edged.Add(130);
            if (comes) h.ObservePartState(13, 130, 0, StateChannel.HeatEdge, 0, false, ut);
            h.ObservePartState(13, 130, 0, StateChannel.HeatEdge, edge, comes, ut);
        }
        else if (edged.Remove(130)) h.ObservePartState(13, 130, 0, StateChannel.HeatEdge, 0, true, ut);
    }
    var states = h.Track(13).States;
    Check(states.HeatParts.Count == 1 && states.HeatParts.Contains(130), "a part rimmed but never glowing is known to have heat");
    Check(h.TryPartStateAt(130, 0, StateChannel.HeatEdge, 5, out float early) && early == 0
        && h.TryPartStateAt(130, 0, StateChannel.HeatEdge, 10.05, out float justBefore) && justBefore == 0,
        "before the rim comes on it reads as none, not as its first reading");
    double worst = 0;
    for (double ut = 10.5; ut < 39.5; ut += 0.1)
    {
        h.TryPartStateAt(130, 0, StateChannel.HeatEdge, ut, out float edge);
        worst = Math.Max(worst, Math.Abs(edge - HeatEdge.Of(Temp(ut), 2000, 300, 2000, 0.75f)));
    }
    Check(worst < 0.003, $"while on it reads back within {worst * 2000:F1} K");
    Check(h.TryPartStateAt(130, 0, StateChannel.HeatEdge, 40.2, out float after) && after == 0
        && h.TryPartStateAt(130, 0, StateChannel.HeatEdge, 39.8, out float last) && last > 0.75f,
        "it goes off at once as the part cools under the threshold, without a fade through it");
    int corners = states.Lines[PartStateHistory.KeyOf(130, 0, StateChannel.HeatEdge)].Count;
    Console.WriteLine($"     a minute of rim: {corners} corners, {h.Bytes - before} bytes");

    h.ObservePartState(13, 130, 0, StateChannel.SkinHeat, 0.16f, true, 100);
    var back = NewRing();
    Check(back.Load(h.Save(120, 1 << 20, out _), 120, out string error) && error == null && back.Track(13).States.HeatParts.Contains(130)
        && back.TryPartStateAt(130, 0, StateChannel.HeatEdge, 20, out float saved) && h.TryPartStateAt(130, 0, StateChannel.HeatEdge, 20, out float kept) && saved == kept,
        "a rim comes back from a save, with the part known to have heat");
    h.Rewind(50);
    Check(h.Track(13).States.HeatParts.Contains(130) && !h.TryPartStateAt(130, 0, StateChannel.SkinHeat, 60, out _),
        "losing a part's glow keeps it known while its rim is still recorded");
    h.Rewind(5);
    Check(h.Track(13).States.HeatParts.Count == 0, "a rewind to before both forgets the part had heat");
}

/* ---- Who sat in which seat ---- */
{
    var r = new DVec3(700000, 0, 0);
    var v = new DVec3(0, 2300, 0);
    List<SeatRecord> Crew(params (string kerbal, uint part, byte seat)[] seats) =>
        seats.Select(s => new SeatRecord { Kerbal = s.kerbal, Part = s.part, Seat = s.seat }).ToList();
    void Board(LightHistory ring, uint pid, double ut) => ring.Sample(LightHistory.CraftKey(pid), State(ut, Kerbin, r + new DVec3(pid * 10, 0, 0), v), false, false);

    var h = NewRing();
    Board(h, 1, 100);
    Board(h, 2, 100);
    h.ObserveCrew(1, 100, Crew(("Bill", 10, 1), ("Jeb", 10, 0)));
    h.ObserveCrew(2, 100, Crew());
    long bytes = h.Bytes;
    h.ObserveCrew(1, 120, Crew(("Jeb", 10, 0), ("Bill", 10, 1)));
    Check(h.Track(1).Seats.Records.Count == 1 && h.Bytes == bytes, "the same crew in another order adds nothing");
    Check(h.SeatAt("Jeb", 150, out uint craft) == SeatAnswer.Seated && craft == 1, "a kerbal on record in a seat is seated, on its craft");
    Check(h.SeatAt("Jeb", 50, out _) == SeatAnswer.NoRecord, "before the record starts there is no answer");
    Check(h.SeatAt("Val", 150, out _) == SeatAnswer.NotSeated, "a kerbal in no seat of any craft on record is not seated");

    /* Jeb goes out on EVA at 200: a new craft with nobody seated, and one seat fewer on the ship. */
    Board(h, 3, 200);
    h.ObserveCrew(3, 200, Crew());
    h.ObserveCrew(1, 200, Crew(("Bill", 10, 1)));
    Check(h.SeatAt("Jeb", 199.9, out _) == SeatAnswer.Seated && h.SeatAt("Jeb", 200, out _) == SeatAnswer.NotSeated,
        "a kerbal who went out is seated up to the change and not after");
    /* Val boards at 260, and the ship is destroyed at 300. */
    h.ObserveCrew(1, 260, Crew(("Bill", 10, 1), ("Val", 10, 0)));
    h.Destroyed(1, 300, h.Generation);
    Check(h.SeatAt("Val", 255, out _) == SeatAnswer.NotSeated, "a kerbal who boards after the instant was not seated at it");
    Check(h.SeatAt("Bill", 299, out _) == SeatAnswer.Seated && h.SeatAt("Val", 280, out _) == SeatAnswer.Seated,
        "a kerbal who died after the instant was seated at it");
    Check(h.SeatAt("Bill", 301, out _) == SeatAnswer.NotSeated, "after the craft's end nobody sits in it");
    h.ObserveCrew(1, 310, Crew(("Bill", 10, 1)));
    Check(h.Track(1).Seats.Records.Count == 3, "a craft that has ended keeps no more crew");

    /* On foot: an EVA kerbal is in its own craft but in no seat, and a boarding moves it back. */
    var foot = NewRing();
    Board(foot, 1, 100);
    foot.ObserveCrew(1, 100, Crew(("Jeb", 10, 0)));
    Board(foot, 5, 200);
    foot.ObserveCrew(5, 200, Crew(("Jeb", 50, SeatRecord.OnFoot)));
    foot.ObserveCrew(1, 200, Crew());
    Check(foot.SeatAt("Jeb", 250, out uint evaCraft) == SeatAnswer.NotSeated && evaCraft == 5, "a kerbal on EVA is not seated, and is in its EVA craft");
    foot.ObserveCrew(1, 300, Crew(("Jeb", 10, 0)));
    foot.Destroyed(5, 300, foot.Generation);
    Check(foot.SeatAt("Jeb", 310, out uint aboard) == SeatAnswer.Seated && aboard == 1, "boarding again seats it in the ship");
    Check(foot.SeatAt("Jeb", 150, out uint first) == SeatAnswer.Seated && first == 1 && foot.SeatAt("Jeb", 50, out uint none) == SeatAnswer.NoRecord && none == 0,
        "the craft follows the instant asked about, and is none with no record");
    Check(foot.SeatAt("Val", 250, out uint nowhere) == SeatAnswer.NotSeated && nowhere == 0, "a kerbal in no craft is in none");
    foot.ObserveCrew(1, 400, Crew(("Jeb", 10, 0), ("Bill", 11, SeatRecord.OnFoot)));
    Check(foot.SeatAt("Bill", 410, out uint seatCraft) == SeatAnswer.NotSeated && seatCraft == 1, "an external seat is on foot, in the craft of the seat");
    var reloaded = NewRing();
    reloaded.Load(foot.Save(410, 1 << 20, out _), 410, out string footError);
    Check(footError == null && reloaded.SeatAt("Jeb", 250, out uint savedEva) == SeatAnswer.NotSeated && savedEva == 5,
        "being on foot is kept through a save");

    /* A craft whose crew was never looked at leaves no answer for anyone it might hold. */
    var unknown = NewRing();
    Board(unknown, 1, 100);
    Board(unknown, 4, 100);
    unknown.ObserveCrew(1, 100, Crew(("Jeb", 10, 0)));
    Check(unknown.SeatAt("Val", 150, out _) == SeatAnswer.NoRecord && unknown.SeatAt("Jeb", 150, out _) == SeatAnswer.Seated,
        "a craft with no crew on record makes not seated unknown, but a seat on record still counts");

    /* The same instant: the later word wins. */
    var same = NewRing();
    Board(same, 1, 100);
    same.ObserveCrew(1, 100, Crew(("Jeb", 10, 0)));
    same.ObserveCrew(1, 130, Crew());
    same.ObserveCrew(1, 130, Crew(("Jeb", 10, 0)));
    Check(same.Track(1).Seats.Records.Count == 1, "a change taken back at the same instant leaves one record");

    /* Rewind. */
    var back = NewRing();
    Board(back, 1, 100);
    back.ObserveCrew(1, 100, Crew(("Jeb", 10, 0)));
    Board(back, 1, 200);
    back.ObserveCrew(1, 200, Crew());
    back.Rewind(150);
    Check(back.Track(1).Seats.Records.Count == 1 && back.SeatAt("Jeb", 149, out _) == SeatAnswer.Seated, "a rewind drops the crew changes after it");
    back.Rewind(50);
    Check(back.Track(1) == null || back.Track(1).Seats == null, "a rewind before the first record leaves the crew to be looked at again");

    /* Trim: the record in force at the floor stays. */
    var trimmed = NewRing();
    Board(trimmed, 1, 100);
    trimmed.ObserveCrew(1, 100, Crew(("Jeb", 10, 0)));
    trimmed.ObserveCrew(1, 500, Crew(("Bill", 10, 0)));
    trimmed.ObserveCrew(1, 1500, Crew(("Val", 10, 0)));
    Board(trimmed, 1, 2000);
    trimmed.Trim(2000);
    var kept = trimmed.Track(1).Seats.Records;
    Check(trimmed.FloorUt > 500 && trimmed.FloorUt < 1500 && kept.Count == 2 && kept[0].Ut == 500,
        $"a trim keeps the crew in force at the floor ({trimmed.FloorUt:F0}) and what came after");
    Check(trimmed.SeatAt("Bill", trimmed.FloorUt + 1, out _) == SeatAnswer.Seated && trimmed.SeatAt("Jeb", trimmed.FloorUt - 1, out _) == SeatAnswer.NoRecord,
        "a read at the floor still works, and none below it");

    /* Save and load. */
    var saved = h.Save(400, 1 << 20, out _);
    var read = NewRing();
    Check(read.Load(saved, 400, out string seatErr) && seatErr == null && read.LoadNote == null, $"a save with crew loads ({seatErr})");
    bool alike = true;
    foreach (var kerbal in new[] { "Jeb", "Bill", "Val", "Nobody" })
        for (double ut = 90; ut <= 320; ut += 2.5)
            alike &= h.SeatAt(kerbal, ut, out uint a) == read.SeatAt(kerbal, ut, out uint b) && a == b;
    Check(alike, "every kerbal reads the same seat at every instant after a load");
    Check(ReferenceEquals(read.Track(1).Seats.Records[0].Seats[1].Kerbal, read.Track(1).Seats.Records[1].Seats[0].Kerbal),
        "a name read back many times is kept once");
    int seatSection = saved.AsSpan().LastIndexOf("SEAT"u8);
    var withoutSeats = NewRing();
    Check(seatSection > 0 && withoutSeats.Load(saved.AsSpan(0, seatSection).ToArray(), 400, out _) && withoutSeats.LoadNote == null
        && withoutSeats.Track(1).Seats == null && withoutSeats.SeatAt("Jeb", 150, out _) == SeatAnswer.NoRecord,
        "a save from before crew was recorded loads, and has no answer for who sat where");
    var shippedSeats = NewRing();
    Check(shippedSeats.Load(LightHistory.FromSaveText(OldSave.Text), 200, out _) && shippedSeats.SeatAt("Jeb", 150, out _) == SeatAnswer.NoRecord,
        "a save written by version 1.13.2 has no answer for who sat where");
    var partSave = h.Save(400, 1 << 20, out _);
    var loadedEarly = NewRing();
    loadedEarly.Load(partSave, 230, out _);
    Check(loadedEarly.SeatAt("Val", 270, out _) == SeatAnswer.NotSeated && loadedEarly.Track(1).Seats.Records.Count == 2,
        "a load at an earlier instant drops the crew changes after it");
    var hurtSeats = (byte[])saved.Clone();
    hurtSeats[seatSection + 12] ^= 0x7F;
    var hurtRing = NewRing();
    Check(hurtRing.Load(hurtSeats, 400, out string hurtErr) && hurtErr == null && hurtRing.TrackCount == h.TrackCount && hurtRing.Track(1).Seats == null,
        "damage in the crew section drops the crew and keeps the craft");
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

struct Walk : IBodyWalk
{
    public int[][] Children;
    public int[] Parents;
    public bool[] Reversed;
    public int ChildCount(int body) => Children[body].Length;
    public int Child(int body, int i) => Children[body][i];
    public int Parent(int body) => Parents[body];
    bool IBodyWalk.Reversed(int body) => Reversed[body];
}

/* Kerbin on a circle about the Sun and the Mun on one about Kerbin, in one plane. */
struct ConicTree : IBodyTree
{
    public const double KerbinR = 1.3599840256e10, MunR = 1.2e7;
    public static readonly double KerbinW = Math.Sqrt(1.1723328e18 / (KerbinR * KerbinR * KerbinR));
    public static readonly double MunW = Math.Sqrt(3.5316e12 / (MunR * MunR * MunR));

    public static DVec3 MunAt(double ut) => Circle(MunR, MunW, ut);
    private static DVec3 Circle(double r, double w, double ut) => new DVec3(r * Math.Cos(w * ut), r * Math.Sin(w * ut), 0);

    public bool TryParent(int body, out int parent)
    {
        parent = body == 2 ? 1 : 0;
        return body == 1 || body == 2;
    }

    public bool TryOffset(int body, double ut, out DVec3 offset)
    {
        offset = body == 1 ? Circle(KerbinR, KerbinW, ut) : body == 2 ? MunAt(ut) : default;
        return body == 1 || body == 2;
    }
}

/* A circular conic in the bodies' plane. */
struct CircleConic : IConic
{
    public double R, W;

    public bool Offset(double ut, out DVec3 offset)
    {
        offset = new DVec3(R * Math.Cos(W * ut), R * Math.Sin(W * ut), 0);
        return true;
    }
}
