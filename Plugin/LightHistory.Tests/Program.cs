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
        h.Trim(200);
        return h;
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
    later.SetLightSpeed(3e5);
    Check(later.TrackCount == 0, "once game time passed with the ring off, it starts empty");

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
