using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Kerbcast;
using Kerbcast.Api;

/* A craft shown on the ground it stood on, and its path read ahead for that ground, with places rounded as Unity is given them. */
static class GroundPlacement
{
    private const double R = 200000;
    private static DQuat Rounded(DQuat q) => new DQuat((float)q.X, (float)q.Y, (float)q.Z, (float)q.W);
    private static DVec3 Rounded(DVec3 v) => new DVec3((float)v.X, (float)v.Y, (float)v.Z);

    public static void Run(Action<bool, string> check, PastGroundFace[] faces, Func<double, double, double, double> hills)
    {
        Landed(check, faces, hills);
        Sphere(check, faces, hills);
        Due(check);
        Descent(check, faces, hills);
        Budget(check);
        Shares(check, faces, hills);
        SetUp(check, faces);
        NeverStartsTerrain(check);
    }

    /* Stock's own numbers for the Mun: 15 vertices a side, finest level 9. */
    private static void SetUp(Action<bool, string> check, PastGroundFace[] faces)
    {
        string Why(bool? mods = true, double radius = R, double high = R + 8000, int level = 9, int side = 15, float size = 1f) =>
            PastGroundMath.WhyNoHeights(mods, radius, high, level, side, size);
        check(Why() == null, "set up: a body whose height mods are listed has heights, its sphere started or reset");
        check(Why(mods: null) == null && Why(high: double.NaN) == null, "set up: a list that cannot be read, or an odd limit, stops nothing");
        check(Why(mods: false).Contains("height mods"), "set up: a body never set up says its mods are missing");
        check(Why(mods: null, high: 0).Contains("height limit"), "set up: without the list, the limit set along with it tells");
        check(Why(radius: 0).Contains("radius") && Why(radius: double.NaN).Contains("radius"), "set up: no radius is named");
        check(Why(level: 0).Contains("level 0") && Why(level: 21).Contains("level 21"), "set up: an unusable finest level is named");
        check(Why(side: 16).Contains("16 vertices") && Why(side: 2).Contains("2 vertices") && Why(size: 2f).Contains("size 2"), "set up: a quad cut some other way is named");

        /* A mod whose noise was never made. */
        var broken = new World(R, 8, faces, (x, y, z) => new NoiseMod().Height(x), 1200);
        broken.Tiles.Aim(0, 0, R + 500);
        broken.Tiles.Work(50);
        check(broken.Tiles.Failure != null && broken.Tiles.Failure.Contains("NullReferenceException in NoiseMod.Height"), $"set up: a mod that is not ready is named ({broken.Tiles.Failure})");
    }

    private sealed class NoiseMod
    {
        private readonly Func<double, double> _noise = null;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public double Height(double x) => _noise.Invoke(x);
    }

    /* Ground is wanted most for a body the active craft has left, whose sphere stock has reset: the log line alone may read that. */
    private static void NeverStartsTerrain(Action<bool, string> check, [CallerFilePath] string here = null)
    {
        string ground = File.ReadAllText(Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast", "PastGround.cs"));
        int from = ground.IndexOf("private void SayStarted()", StringComparison.Ordinal), to = ground.IndexOf("private void SayNone()", StringComparison.Ordinal);
        check(from > 0 && to > from, "terrain: the log line is where this looks for it");
        string rest = ground.Remove(from, to - from);
        check(!new[] { ".isStarted", ".isAlive", ".isActive", ".isDisabled" }.Any(rest.Contains), "terrain: ground never depends on the live sphere being started");
        check(!new[] { "StartSphere", "ForceStart", "StartUpSphere", "ActivateSphere", "ResetSphere", "ResetAndWait", "RebuildSphere", "SetTarget", "ForceInitPQS", "SetPQSActive", "OnSetup()" }.Any(ground.Contains),
            "terrain: and never starts, resets or sets up one");
    }

    private static double Radius(Func<double, double, double, double> hills, DVec3 d) => R + 0.5 * hills(d.X, d.Y, d.Z);

    private static World Ground(PastGroundFace[] faces, Func<double, double, double, double> hills) =>
        new World(R, 8, faces, (x, y, z) => Radius(hills, new DVec3(x, y, z)), 1200);

    /* How far along `dir` from `from` the triangles are met, NaN when they are not. Negative is behind. */
    private static double Along(IEnumerable<DVec3[]> triangles, DVec3 from, DVec3 dir)
    {
        double best = double.NaN;
        foreach (var p in triangles)
        {
            var n = DVec3.Cross(p[1] - p[0], p[2] - p[0]);
            double d = DVec3.Dot(n, dir);
            if (Math.Abs(d) < 1e-12) continue;
            double s = DVec3.Dot(n, p[0] - from) / d;
            var at = from + dir * s;
            bool inside = true;
            for (int k = 0; k < 3 && inside; k++) inside = DVec3.Dot(DVec3.Cross(p[(k + 1) % 3] - p[k], at - p[k]), n) >= -1e-9 * DVec3.Dot(n, n);
            if (inside && (double.IsNaN(best) || Math.Abs(s) < Math.Abs(best))) best = s;
        }
        return best;
    }

    private static void Landed(Action<bool, string> check, PastGroundFace[] faces, Func<double, double, double, double> hills)
    {
        /* Turning about 9 m/s at the equator, with the planetarium and the body's own axes at odd angles. */
        var spin = new DVec3(0, -4.5e-5, 0);
        var planetarium = DQuat.FromRotationVector(new DVec3(0.2, 1.1, -0.4));
        var axesAt0 = DQuat.FromRotationVector(new DVec3(0, 0.7, 0));
        var dir = new DVec3(0.31, 0.12, 0.94).Normalized;
        var w = Ground(faces, hills);

        /* A spot on the ground as drawn, which a craft's legs rest on: stock's own triangles. */
        var over = dir * (Radius(hills, dir) + 4);
        w.Tiles.Aim(over.X, over.Y, over.Z);
        w.Finish();
        var site = over - dir * Along(w.Placed(over.X, over.Y, over.Z), default, dir * -1);

        double worst = 0, spot = 0;
        const double shown = 5000;
        foreach (double later in new[] { 1.0, 60, 1300, 40000, 864000 })
        {
            double now = shown + later;
            DQuat AxesAt(double ut) => (DQuat.FromRotationVector(spin * ut) * axesAt0).Normalized;
            /* The record: at rest on the surface, in the ring's frame, with an entry some time before the instant shown. */
            var h = new LightHistory { SystemDiameterM = 2.4e11 };
            h.SetBodies(new[] { new HistoryBody { Index = 0, Mu = 6.5e10, SoiRadius = 2.4e6, Radius = R } });
            h.SetKeep(1e7);
            var ringSpin = planetarium.Conjugate.Rotate(spin);
            foreach (double ut in new[] { shown - 700, shown + 300 })
            {
                var p = planetarium.Conjugate.Rotate(AxesAt(ut).Rotate(site));
                h.Sample(LightHistory.CraftKey(1), new HistoryState
                {
                    Ut = ut, Body = 0, Kind = HistoryKind.Surface, Position = p, Velocity = DVec3.Cross(ringSpin, p), AngularVelocity = ringSpin,
                    Attitude = (planetarium.Conjugate * AxesAt(ut)).Normalized,
                }, false, false);
            }
            h.SetComposition(1, shown - 700, new[] { new PartRecord { Pid = 10, Name = "camera", Px = 0, Py = 1.5f, Pz = 0.4f, Qw = 1, RadiusM = 1 } }, 0, 0, 0);
            if (PastLens.Find(h, 1, 10, shown, out var mount) != UndrawnReason.None)
            {
                check(false, $"landed: the craft is on record {later:N0} s back");
                continue;
            }
            /* As the picture is placed: the body as it stands now, the lens at the origin. */
            var toWorld = PastLens.PastToWorld(planetarium, PastLens.BodyTurn(spin, now, shown));
            var eye = toWorld.Rotate(mount.PartPosition);
            var foot = Rounded(PastLens.Local(eye, toWorld.Rotate(mount.State.Position), out _));
            var axes = AxesAt(now);
            var lens = axes.Conjugate.Rotate(eye);
            w.Tiles.Aim(lens.X, lens.Y, lens.Z);
            w.Finish();
            var drawn = w.Placed(lens.X, lens.Y, lens.Z).Select(t => t.Select(p => Rounded(axes).Rotate(Rounded(p))).ToArray());
            double gap = Math.Abs(Along(drawn, foot, axes.Rotate(dir) * -1));
            worst = double.IsNaN(gap) ? double.PositiveInfinity : Math.Max(worst, gap);
            spot = Math.Max(spot, (axes.Conjugate.Rotate(eye + foot) - site).Magnitude);
        }
        check(worst < 0.05, $"landed: from a second to ten days later the craft stands on the drawn ground to {worst * 100:F2} cm");
        check(spot < 0.05, $"landed: and at its own spot on it to {spot * 100:F2} cm");
    }

    private static void Sphere(Action<bool, string> check, PastGroundFace[] faces, Func<double, double, double, double> hills)
    {
        /* The scaled sphere, drawn from its own camera, and the ground, from the lens, put one spot of the body in one direction. */
        const double k = 6000, pixel = 60.0 / 1080 * Math.PI / 180;
        double worst = 0;
        int rays = 0, bare = 0;
        var random = new Random(5);
        foreach (double height in new[] { 30.0, 5000, 60000 })
        {
            var w = Ground(faces, hills);
            var dir = new DVec3(0.31, 0.12, 0.94).Normalized;
            var axes = DQuat.FromRotationVector(new DVec3(0, 2.1, 0));
            var lens = dir * (Radius(hills, dir) + height);
            w.Tiles.Aim(lens.X, lens.Y, lens.Z);
            w.Finish();
            var drawn = w.Placed(lens.X, lens.Y, lens.Z).ToList();
            /* The body some way off the scene's origin, as when the active craft is elsewhere. */
            var body = new DVec3(3e6, -1e6, 9e6);
            var eyeScaled = Rounded((body + axes.Rotate(lens)) * (1 / k));
            var bodyScaled = Rounded(body * (1 / k));
            foreach (var t in drawn)
            {
                if (random.Next(40) != 0 || t[0].Magnitude < 20000) continue;
                var ground = Rounded(axes).Rotate(Rounded(t[0]));
                var sphere = bodyScaled + axes.Rotate((lens + t[0]) * (1 / k)) - eyeScaled;
                worst = Math.Max(worst, DVec3.Cross(ground.Normalized, sphere.Normalized).Magnitude);
            }
            /* Every line of sight that would meet even the lowest sphere the ground could have meets the drawn ground. */
            double dip = Math.Asin((R - 1000) / lens.Magnitude) - 2 * pixel;
            var side = DVec3.Cross(dir, new DVec3(0, 1, 0)).Normalized;
            var other = DVec3.Cross(dir, side);
            for (int i = 0; i < 60; i++, rays++)
            {
                double round = i * Math.PI / 30, off = i % 3 == 0 ? dip : dip * random.NextDouble();
                var ray = dir * -Math.Cos(off) + (side * Math.Cos(round) + other * Math.Sin(round)) * Math.Sin(off);
                if (!drawn.Any(t => Along(new[] { t }, default, ray) > 0)) bare++;
            }
        }
        check(worst < pixel, $"sphere: past 20 km the ground and the sphere under it line up to {worst / pixel:F2} pixels");
        check(bare == 0, $"sphere: no line of sight reaches it past the edge of the ground ({bare} of {rays})");
    }

    private static void Due(Action<bool, string> check)
    {
        var into = new DVec3[PastGroundPath.MaxPoints];
        int reads = 0;
        DVec3? Orbit(double ut)
        {
            reads++;
            double a = ut * 0.003;
            return new DVec3(Math.Cos(a), 0, Math.Sin(a)) * (R + 12000);
        }
        var path = new PastGroundPath();
        check(path.Due(1000, 5000, false, 0), "path: read when first watched");
        int n = path.Read(1000, 5000, 0, Orbit, () => R, into);
        check(n > 20 && n < 100 && reads == 241, $"path: two minutes ahead, {n} places kept of {reads} read");
        int due = 0;
        for (double t = 1000; t < 1059; t += 0.02) if (path.Due(t, 4000 + t, false, 0)) due++;
        check(due == 0, "path: not read again while the clock runs along it");
        check(path.Due(1061, 5061, false, 0), "path: read again once half is used up");
        check(path.Due(900, 4900, false, 0) && path.Due(3000, 5000, false, 0), "path: and when the clock is moved off it");
        check(!path.Due(1010, 5000, false, 0) && path.Due(1010, 5000, false, 1), "path: and when game time jumps");
        due = 0;
        for (double now = 5000; now < 5600; now += 0.02) if (path.Due(1000, now, false, 0)) due++;
        check(due == 0, "path: a clock held at one instant reads nothing more");

        /* A craft lost five seconds after what is shown, learnt of before the picture gets there. */
        path.Forget();
        path.Read(1000, 1004.7, 0, Orbit, () => R, into);
        check(path.Due(1000.1, 1005.23, true, 0), "path: read again when the record comes to its end");
        n = path.Read(1000.1, 1005.23, 0, Orbit, () => R, into);
        check((into[n - 1] - Orbit(1005.23).Value).Magnitude < 1e-6, "path: up to the very last place, where the craft came down");
        check(!path.Due(1004, 1005.23, true, 0), "path: and then no more");

        path.Forget();
        due = 0;
        for (double now = 5000; now < 5060; now += 0.02)
            if (path.Due(now - 6, now, false, 0))
            {
                due++;
                path.Read(now - 6, now, 0, Orbit, () => R, into);
            }
        check(due >= 15 && due <= 25, $"path: six seconds behind the present it is read every few seconds ({due} times a minute)");
        path.Forget();
        n = path.Read(1000, 5000, 0, ut => ut < 1010 ? (DVec3?)null : new DVec3(0, R + 3, 0), () => R, into);
        check(n == 1, "path: a craft at rest is one place, and instants that need no ground give none");
        n = path.Read(1000, 5000, 0, ut => null, () => R, into);
        check(n == 0, "path: nothing near a body, nothing to build");
    }

    /* A fall from 15 km to a crash at over 200 m/s, shown 40 s late, at 20 us a height on the frame's budget. */
    private static void Descent(Action<bool, string> check, PastGroundFace[] faces, Func<double, double, double, double> hills)
    {
        double clock = 0;
        var w = new World(R, 8, faces, (x, y, z) =>
        {
            clock += 0.02;
            return Radius(hills, new DVec3(x, y, z));
        }, 1200, () => clock);
        const double fall = 90, late = 40;
        DVec3 At(double ut)
        {
            double t = Math.Max(0, Math.Min(ut, fall)) / fall, a = 0.18 * t;
            var d = new DVec3(Math.Sin(a), 0.2, Math.Cos(a)).Normalized;
            return d * (Radius(hills, d) + 0.5 + 15000 * (1 - t) * (1 - 0.3 * t));
        }
        var path = new PastGroundPath();
        var into = new DVec3[PastGroundPath.MaxPoints];
        var flat = new double[3 * PastGroundPath.MaxPoints];
        int first = -1, gaps = 0, frame = 0;
        for (double now = late; now - late <= fall; now += 0.02, frame++)
        {
            double shown = now - late, end = Math.Min(now, fall);
            if (path.Due(shown, end, now > fall, 0))
            {
                int n = path.Read(shown, end, 0, ut => At(ut), () => R, into);
                for (int i = 0; i < n; i++) (flat[3 * i], flat[3 * i + 1], flat[3 * i + 2]) = (into[i].X, into[i].Y, into[i].Z);
                w.Tiles.PreparePath(flat, n);
            }
            w.Tiles.Work(PastGroundBudget.FrameMs);
            var lens = At(shown);
            w.Tiles.Aim(lens.X, lens.Y, lens.Z);
            if (w.Tiles.Usable && first < 0) first = frame;
            if (!w.Tiles.Usable && first >= 0) gaps++;
        }
        check(first >= 0 && first < 400, $"descent: ground to show from frame {first}");
        check(gaps == 0, $"descent: then all the way to the crash, never lost ({gaps} frames without)");
        check(w.Tiles.NearReady, "descent: and at its finest where the craft came down");
    }

    private static void Shares(Action<bool, string> check, PastGroundFace[] faces, Func<double, double, double, double> hills)
    {
        const string mun = "Mun", kerbin = "Kerbin";
        int made = 0, dropped = 0;
        var shares = new PastGroundShares<string, World>((craft, body) => { made++; return Ground(faces, hills); }, _ => dropped++);
        DVec3 Over(double angle)
        {
            var d = new DVec3(Math.Sin(angle), 0.2, Math.Cos(angle)).Normalized;
            return d * (Radius(hills, d) + 3);
        }
        World Take(uint camera, uint craft, string body, DVec3 lens, int f, out bool leads, out bool began) =>
            shares.Take(camera, craft, body, lens, R, f, f * 0.02f, out leads, out began);

        /* Two cameras of one craft, watched together: one shown over the Mun, one back on Kerbin, each asked for in turn every frame. */
        World a = null, b = null, c = null;
        bool same = true;
        int frame = 0;
        for (; frame < 400; frame++)
        {
            var wasA = a;
            var wasB = b;
            a = Take(1, 7, mun, Over(0), frame, out _, out _);
            a.Tiles.Aim(Over(0).X, Over(0).Y, Over(0).Z);
            b = Take(2, 7, kerbin, Over(0), frame, out _, out _);
            b.Tiles.Aim(Over(0).X, Over(0).Y, Over(0).Z);
            same &= frame == 0 || (ReferenceEquals(a, wasA) && ReferenceEquals(b, wasB));
            a.Tiles.Work(1);
            b.Tiles.Work(1);
        }
        check(same && made == 2 && a != b && a.Tiles.Usable && b.Tiles.Usable, "shares: a craft's cameras shown over two bodies each have ground, and keep it");

        /* A third a few metres from the first shares its ground; one at an instant far along the path does not. */
        c = Take(3, 7, mun, Over(0) + new DVec3(8, 0, 0), frame, out bool leads, out bool began);
        check(ReferenceEquals(c, a) && !leads && !began, "shares: cameras side by side share one, and the first one's path is built for");
        var far = Take(4, 7, mun, Over(0.3), frame, out leads, out began);
        check(!ReferenceEquals(far, a) && leads && began && made == 3, "shares: one shown the same body from far away gets its own");
        var piece = Take(7, 8, mun, Over(0) + new DVec3(0, 8, 0), frame, out leads, out began);
        check(ReferenceEquals(piece, a) && !leads && !began && made == 3, "shares: so does a camera on another craft beside it, such as a piece broken off");
        var other = Take(5, 8, mun, Over(0.6), frame, out _, out _);
        check(!ReferenceEquals(other, a) && made == 4, "shares: another craft's elsewhere gets its own");
        for (uint i = 1; i <= 5; i++) if (i != 3) Take(i, i == 5 ? 8u : 7u, i == 2 ? kerbin : mun, i == 4 ? Over(0.3) : i == 5 ? Over(0.6) : Over(0), frame, out _, out _);
        check(Take(6, 9, mun, Over(1), frame, out leads, out _) == null && !leads && shares.Count == 4, "shares: with all of them watched there is none to spare");

        /* The first goes on, out of the third's reach, and then is no longer watched. */
        frame++;
        check(ReferenceEquals(Take(1, 7, mun, Over(0.5), frame, out leads, out began), a) && leads && !began, "shares: a camera keeps its ground as it moves");
        Take(2, 7, kerbin, Over(0), frame, out _, out _);
        Take(4, 7, mun, Over(0.3), frame, out _, out _);
        frame += 2;
        Take(2, 7, kerbin, Over(0), frame, out _, out _);
        Take(4, 7, mun, Over(0.3), frame, out _, out _);
        check(ReferenceEquals(Take(3, 7, mun, Over(0.5), frame, out leads, out began), a) && leads && began, "shares: the next camera there takes it over, and its path is built for");
        check(Take(6, 9, mun, Over(1), frame, out _, out _) != null && dropped == 1 && shares.Count == 4, "shares: one nobody watches is given up to a camera that needs it");
        shares.Expire(frame * 0.02f + 4.9f);
        check(shares.Count == 4, "shares: a viewer may look away for a moment");
        shares.Expire(frame * 0.02f + 5.1f);
        check(shares.Count == 0 && dropped == made, "shares: and after that nothing is left of them");
    }

    private static void Budget(Action<bool, string> check)
    {
        double clock = 0;
        var spent = new double[3];
        bool over = false;
        for (int frame = 0; frame < 300; frame++)
        {
            double from = clock;
            PastGroundBudget.Share(3, frame, 2, () => clock, (i, ms) =>
            {
                spent[i] += ms;
                clock += ms;
            });
            over |= clock - from > 2.0001;
        }
        check(!over && spent.All(s => Math.Abs(s - 200) < 1), "budget: one slice a frame however many ask, shared evenly");
        var asked = new List<int>();
        PastGroundBudget.Share(3, 1, 2, () => clock, (i, ms) =>
        {
            asked.Add(i);
            clock += 0.1;
        });
        check(asked.SequenceEqual(new[] { 1, 2, 0 }), "budget: what one leaves the next takes");
    }
}
