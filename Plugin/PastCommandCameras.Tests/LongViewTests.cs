using System;
using System.Collections.Generic;
using System.Diagnostics;
using Kerbcast;
using Kerbcast.Api;

/* How far back the world model's past views reach, what they cost, and what thinning them must leave alone. */
static partial class Program
{
    const double Step = 0.52;
    const int Craft = 30;
    const int Sites = 8;
    const double Mu = 3.5316e12;

    static readonly string[] s_sites = Array.ConvertAll(new int[Sites], _ => "");
    static readonly string[] s_names = new string[Craft];

    /* A craft on a circular orbit of its own, as a state vector at `ut` that holds for `lasts` seconds. */
    static void Orbiting(WorldModelBuilder b, int craft, double ut, double lasts = 1e9, double ahead = 0)
    {
        double r = 700e3 + 20e3 * craft, n = Math.Sqrt(Mu / (r * r * r)), a = n * ut + craft + ahead / r;
        b.StateVector((uint)(craft + 1), 1, ut, new Vec3d(r * Math.Cos(a), r * Math.Sin(a), 0),
            new Vec3d(-r * n * Math.Sin(a), r * n * Math.Cos(a), 0), ut, ut + lasts);
    }

    static readonly Random s_noise = new Random(7);

    static double Noise(double size) => size * (2 * s_noise.NextDouble() - 1);

    /*
     * A craft coasting, its elements worked out afresh at `ut` with the noise
     * that brings: on a near-circular or level orbit the angles trade with one
     * another by far more than the craft moves. The last few stand on the ground.
     */
    static void Republished(WorldModelBuilder b, int craft, double ut)
    {
        uint pid = (uint)(craft + 1);
        if (craft >= Craft - 6)
        {
            b.Surface(pid, 1, Noise(1e-7), craft % 2 == 0 ? 50 : 180 - 1e-7 * s_noise.Next(2) - 360 * s_noise.Next(2), 70 + Noise(0.1), ut, ut + 1e9);
            return;
        }
        double sma = 700e3 + 20e3 * craft, n = Math.Sqrt(Mu / (sma * sma * sma));
        double trade = Noise(20), node = craft % 2 == 0 ? Noise(40) : 0;
        bool round = craft % 3 == 0;
        double lan = (360 + Noise(1e-8) + node) % 360, argPe = 40 - node + (round ? trade : 0);
        double m = (n * ut + craft - (round ? trade * Math.PI / 180 : 0) + Noise(1e-9)) % (2 * Math.PI);
        b.Conic(pid, 1, craft % 2 == 0 ? Noise(1e-9) : 30, round ? 1e-8 : 0.1, sma * (1 + Noise(1e-9)), lan, argPe, m, ut, ut, ut + 1e9);
    }

    static KinematicsBody BodyOf(int index) => new KinematicsBody { Known = true, Mu = Mu, Radius = 600e3 };

    /* Every site's record of every craft at `ut`, `hidden` left out at the first site. */
    static WorldModelBuilder Full(IWorldModelPublisher p, long seq, double ut, int hidden, Action<WorldModelBuilder, int, double> place = null)
    {
        var b = p.Begin(seq, 1, ut);
        for (int s = 0; s < Sites; s++)
        {
            b.Scope(s_sites[s]);
            b.BindSite(s_sites[s], s_sites[s]);
            for (int c = 0; c < Craft; c++)
            {
                if (s == 0 && c == hidden) continue;
                if (place != null) place(b, c, ut);
                else Orbiting(b, c, ut);
                b.Name(s_names[c]);
                b.Kind("Probe");
                b.Uncertainty(50, 0.1, 0, 0);
                b.Radius(4);
            }
        }
        return b;
    }

    static WorldModelSnapshot SnapAt(WorldModelStore s, double ut) => s.TryViewAt(ut, out var v) ? v.Snapshot : null;

    /* Publishes what `fill` writes every second from 0 to `until`, over a store small enough to be thinned. */
    static WorldModelStore Thinned(double until, double keep, Action<WorldModelBuilder, double> fill, Func<double, long> epoch = null)
    {
        var store = new WorldModelStore(null, _ => { }) { KeepS = () => keep, PastLimitBytes = 3 << 20, BodyOf = BodyOf };
        var pub = store.Attach("modA");
        for (int t = 0; t <= until; t++)
        {
            var b = pub.Begin(t + 1, epoch != null ? epoch(t) : 1, t);
            b.Scope("home");
            fill(b, t);
            b.BindSite("KSC", "home");
            if (pub.Publish(b, out var error) != PublishResult.Accepted) throw new Exception(error);
            Frame(store, t);
        }
        return store;
    }

    static void Crowd(WorldModelBuilder b, double t, int from = 1)
    {
        for (int c = from; c < Craft; c++) Orbiting(b, c, t);
    }

    static void LongViewTests()
    {
        for (int i = 0; i < Sites; i++) s_sites[i] = "site" + i;
        for (int i = 0; i < Craft; i++) s_names[i] = "Relay " + i;
        RealisticLoad("state vectors", null);
        RealisticLoad("conics and landed craft", Republished);
        LightLoad();
        EventsKept();
        LimitCuts();
        ClockOddities();
        PackedRecords();
    }

    /* The heap with everything unreachable collected and the holes closed. */
    static long Held()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        return GC.GetGCMemoryInfo().HeapSizeBytes;
    }

    static void RealisticLoad(string what, Action<WorldModelBuilder, int, double> place)
    {
        const double keep = 4300;
        int cuts = 0;
        var store = new WorldModelStore(m => { if (m.Contains("logged once")) cuts++; }, _ => { }) { KeepS = () => keep, BodyOf = BodyOf };
        var pub = store.Attach("modA");
        long heap = Held();
        int n = (int)(2 * keep / Step);
        double hideAt = 0, showAt = 0;
        long worst = 0, captures = 0, allocated = 0;
        for (int i = 0; i <= n; i++)
        {
            double ut = i * Step;
            bool hide = ut > 6000 && ut < 6100;
            if (hide && hideAt == 0) hideAt = ut;
            if (!hide && hideAt > 0 && showAt == 0) showAt = ut;
            pub.Publish(Full(pub, i + 1, ut, hide ? 7 : -1, place), out _);
            long a0 = GC.GetAllocatedBytesForCurrentThread(), t0 = Stopwatch.GetTimestamp();
            var view = Frame(store, ut);
            captures += Stopwatch.GetTimestamp() - t0;
            allocated += GC.GetAllocatedBytesForCurrentThread() - a0;
            worst = Math.Max(worst, store.PastBytes);
            view.Snapshot.TryFind(view.Snapshot.ScopeOf("site1"), 3, out var r);
            view.Snapshot.TryPath(r, new KinematicsBody { Mu = Mu, Radius = 600e3 }, out _);
        }
        double now = n * Step;
        long held = Held() - heap;
        double gap = 0, recent = 0;
        bool all = true;
        for (double ut = now - keep; ut <= now; ut += 0.37)
        {
            var s = SnapAt(store, ut);
            if (s == null || s.KnowledgeUt > ut) { all = false; continue; }
            gap = Math.Max(gap, ut - s.KnowledgeUt);
            if (ut >= now - WorldModelStore.RecentS) recent = Math.Max(recent, ut - s.KnowledgeUt);
        }
        int probes = 200000;
        long l0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < probes; i++) store.TryViewAt(now - keep * i / probes, out _);
        double lookupNs = (Stopwatch.GetTimestamp() - l0) * 1e9 / Stopwatch.Frequency / probes;
        Console.WriteLine($"  {what}, {Craft} craft, {Sites} sites, every {Step} s, keep {keep} s: {store.PastViews} views, {store.PastBytes / 1048576.0:F1} MB counted "
            + $"({held / 1048576.0:F1} MB of heap, peak {worst / 1048576.0:F1}), {SnapAt(store, now).Bytes} bytes a view, widest gap {gap:F2} s, "
            + $"capture {captures * 1e6 / Stopwatch.Frequency / (n + 1):F1} us and {allocated / (n + 1)} bytes, lookup {lookupNs:F0} ns");
        Check(all && cuts == 0, $"long views: 4300 s of a realistic load is all kept ({what})");
        Check(gap <= 6, $"long views: an older view stands in for no more than a few seconds ({gap:F2})");
        Check(recent <= Step + 1e-6, $"long views: the last {WorldModelStore.RecentS} s keep every view ({recent:F2})");
        Check(worst <= WorldModelStore.DefaultPastLimitBytes, "long views: memory stays within the limit");
        Check(Math.Abs(held - store.PastBytes) < 0.1 * held, $"long views: the memory counted is the memory held ({store.PastBytes} of {held})");
        bool Knows(double ut)
        {
            var s = SnapAt(store, ut);
            return s != null && s.TryFind(s.ScopeOf("site0"), 8, out _);
        }
        Check(Knows(hideAt - 0.01) && !Knows(hideAt) && !Knows(showAt - 0.01) && Knows(showAt),
            "long views: a craft becomes unknown to a site, and known again, at its own moment");
        Check(lookupNs < 5000, $"long views: a lookup stays cheap ({lookupNs:F0} ns)");
    }

    static void LightLoad()
    {
        var store = new WorldModelStore(null, _ => { }) { KeepS = () => 4300 };
        var pub = store.Attach("modA");
        for (int i = 0; i <= 9000; i++)
        {
            pub.Publish(Listed(pub, i + 1, i * Step), out _);
            Frame(store, i * Step);
        }
        Check(store.PastViews >= 8269 && SnapAt(store, 9000 * Step - 4299).KnowledgeUt >= 9000 * Step - 4300,
            $"long views: a light model keeps every view ({store.PastViews})");
    }

    static void EventsKept()
    {
        bool At(WorldModelStore s, double t) => SnapAt(s, t)?.KnowledgeUt == t && SnapAt(s, t - 0.5)?.KnowledgeUt < t;
        const double when = 403;
        WorldModelStore Run(Action<WorldModelBuilder, double> craft0) => Thinned(900, 1000, (b, t) => { craft0(b, t); Crowd(b, t); });

        var plain = Run((b, t) => Orbiting(b, 0, t));
        int thinned = 0;
        for (int t = 300; t < 600; t++) if (!At(plain, t)) thinned++;
        Check(thinned > 150, $"events: with none, older views are thinned ({thinned} of 300 gone)");

        /* One moment can be kept by chance, so a change is moved over a run of seconds and must be kept at each. */
        void Kept(string what, Func<double, Action<WorldModelBuilder, double>> change)
        {
            bool ok = true;
            for (int k = 0; k < 12; k++) ok &= At(Run(change(when + k)), when + k);
            Check(ok, "events: kept at its own moment: " + what);
        }
        Kept("a craft refused", w => (b, t) => { if (t < w) Orbiting(b, 0, t); else b.Refused(1, "lost"); });
        Kept("a craft only listed", w => (b, t) => { if (t < w) Orbiting(b, 0, t); else b.Listed(1); });
        Kept("another refusal", w => (b, t) => b.Refused(1, t < w ? "lost" : "stale", "for " + t));
        Kept("one craft in place of another", w => (b, t) => { if (t < w) b.Listed(1); else b.Listed(900); });
        Kept("a new name", w => (b, t) => { Orbiting(b, 0, t); b.Name(t < w ? "Ship" : "Debris"); });
        Kept("an alias", w => (b, t) => { Orbiting(b, 0, t); if (t >= w) b.Alias(77, 1); });
        Kept("another body", w => (b, t) => b.Surface(1, t < w ? 1 : 2, 0, 0, 0, t, 1e9));
        Kept("a new site", w => (b, t) => { Orbiting(b, 0, t); if (t >= w) b.BindSite("Dessert", "home"); });
        Kept("a place corrected", w => (b, t) => Orbiting(b, 0, t, 1e9, t < w ? 0 : 20e3));
        const double M0 = 1;
        double turn = Math.Sqrt(Mu / (800e3 * 800e3 * 800e3));
        void Coast(WorldModelBuilder b, double t, double lan = 20, double argPe = 30, double ahead = 0, double late = 0) =>
            b.Conic(1, 1, 30, 0.1, 800e3, lan, argPe, (M0 + turn * t + ahead) % (2 * Math.PI), t + late, t, 1e9);
        var coasting = Run((b, t) => Coast(b, t));
        int coasted = 0;
        for (int t = 300; t < 600; t++) if (!At(coasting, t)) coasted++;
        Check(coasted > 150, $"events: a craft coasting under a fresh epoch each time is thinned ({coasted} of 300 gone)");
        Kept("a craft corrected to the far side of its orbit", w => (b, t) => Coast(b, t, ahead: t < w ? 0 : Math.PI));
        Kept("a craft corrected a little along its orbit", w => (b, t) => Coast(b, t, ahead: t < w ? 0 : 0.002));
        Kept("another ascending node", w => (b, t) => Coast(b, t, lan: t < w ? 20 : 110));
        Kept("another argument of periapsis", w => (b, t) => Coast(b, t, argPe: t < w ? 30 : 120));
        Kept("another epoch", w => (b, t) => Coast(b, t, late: t < w ? 0 : 500));
        Kept("a burn, where the craft has yet to move apart", w => (b, t) =>
        {
            if (t < w) b.Conic(1, 1, 0, 0, 800e3, 0, 0, 0, 0, t, 1e9);
            else b.Conic(1, 1, 0, 0.5, 1600e3, 0, turn * w * 180 / Math.PI, 0, w, t, 1e9);
        });
        Kept("a landed craft found elsewhere", w => (b, t) => b.Surface(1, 1, 0, t < w ? 50 : 50.1, 70, t, 1e9));
        Kept("a landed craft found far lower", w => (b, t) => b.Surface(1, 1, 0, 50, t < w ? 4000 : 70, t, 1e9));
        Kept("another orbit", w => (b, t) => b.Conic(1, 1, 0, 0.1, t < w ? 800e3 : 900e3, 0, 0, 0, 0, t, 1e9));

        bool epochs = true;
        for (int k = 0; k < 12; k++)
        {
            double w = when + k;
            epochs &= At(Thinned(900, 1000, (b, t) => { Orbiting(b, 0, t); Crowd(b, t); }, t => t < w ? 1 : 2), w);
        }
        Check(epochs, "events: kept at its own moment: a new epoch");

        var windows = Run((b, t) => Orbiting(b, 0, t, 3));
        bool holds = true;
        for (double t = 300; t < 600; t += 0.25)
        {
            var s = SnapAt(windows, t);
            holds &= s.TryFind(s.ScopeOf("home"), 1, out var r) && r.ValidUntilUt >= t;
        }
        Check(holds, "events: no record stands in past its own window");
    }

    static void LimitCuts()
    {
        var logs = new List<string>();
        var store = new WorldModelStore(m => { if (m.Contains("logged once")) logs.Add(m); }, _ => { }) { KeepS = () => 4300, PastLimitBytes = 2 << 20 };
        Frame(store, -1);
        var pub = store.Attach("modA");
        int n = 3000;
        long worst = 0;
        for (int i = 0; i <= n; i++)
        {
            pub.Publish(Full(pub, i + 1, i * Step, -1), out _);
            Frame(store, i * Step);
            worst = Math.Max(worst, store.PastBytes);
        }
        double now = n * Step, reach = 0;
        while (store.TryViewAt(now - reach, out _)) reach += 1;
        Check(worst <= 2 << 20 && logs.Count == 1, $"limit: the views stay under it, and the cut is logged once ({logs.Count}: {(logs.Count > 0 ? logs[0] : "")})");
        Check(reach > 200 && reach < 4300 && !store.TryViewAt(0, out _) && !store.TryViewAt(now - reach - 50, out _), $"limit: an instant before the cut has no record (reach {reach:F0} s)");

        store.EndTenure();
        for (int i = 1; i <= 5000; i++) Frame(store, now + i);
        Check(store.TryViewAt(now + 4000, out var truth) && truth.Mode == WorldModelMode.Truth && !store.TryViewAt(now - 10, out _),
            "limit: truth does not answer for an instant whose model's view was let go");
    }

    static void ClockOddities()
    {
        {
            var store = new WorldModelStore(null, _ => { }) { KeepS = () => 4300 };
            var pub = store.Attach("modA");
            for (int i = 0; i < 500; i++)
            {
                pub.Publish(Listed(pub, i + 1, 1000), out _);
                Frame(store, 1000);
            }
            Check(store.PastViews == 1 && SnapAt(store, 1000).Sequence == 500, $"clock: publishes while game time stands still keep the last ({store.PastViews})");
        }
        {
            var store = Thinned(900, 1000, (b, t) => Crowd(b, t));
            long before = store.PastBytes;
            var at = SnapAt(store, 499);
            Frame(store, 500);
            Check(ReferenceEquals(SnapAt(store, 499), at) && store.TryViewAt(501, out var v) && v.Mode == WorldModelMode.Stale && store.PastBytes < before,
                "clock: going back among the thinned views forgets only what came after");
            Frame(store, -5);
            Check(store.PastViews == 1 && !store.TryViewAt(-6, out _), "clock: going back before them all leaves only the view read now");
        }
        {
            var store = new WorldModelStore(null, _ => { }) { KeepS = () => 4300, PastLimitBytes = 1 << 20 };
            var pub = store.Attach("modA");
            bool every = true;
            for (int i = 0; i <= 80; i++)
            {
                pub.Publish(Full(pub, i + 1, i * 50, -1), out _);
                Frame(store, i * 50);
            }
            for (int i = 80; i > 60; i--) every &= SnapAt(store, i * 50).KnowledgeUt == i * 50;
            Check(every, "clock: in time warp no view stands in for one far after it");
        }
    }

    static void PackedRecords()
    {
        var store = new WorldModelStore(null, _ => { }) { KeepS = () => 100 };
        var pub = store.Attach("modA");
        var b = pub.Begin(1, 1, 0);
        b.Scope("home");
        b.Conic(9, 3, 1, 0.2, 3e6, 4, 5, 6, 7, 8, 90);
        b.Attitude(11, new Quatd(0.1, 0.2, 0.3, 0.4), new Vec3d(1, 2, 3));
        b.StateVector(5, 2, 20, new Vec3d(21, 22, 23), new Vec3d(24, 25, 26), 19, 91);
        b.Acceleration(new Vec3d(27, 28, 29));
        b.Uncertainty(31, 32, 33, 34);
        b.Name("Five");
        b.Surface(7, 1, 41, 42, 43, 18, 92);
        b.Attitude(12, new Quatd(0.5, 0.6, 0.7, 0.8), new Vec3d(4, 5, 6));
        b.Radius(44);
        b.Refused(1, "code", "text");
        pub.Publish(b, out _);
        var s = Frame(store, 0).Snapshot;
        int home = s.ScopeOf("home");
        s.TryFind(home, 9, out var conic);
        s.TryFind(home, 5, out var state);
        s.TryFind(home, 7, out var surface);
        s.TryFind(home, 1, out var refused);
        Check(conic.Inclination == 1 && conic.Eccentricity == 0.2 && conic.SemiMajorAxis == 3e6 && conic.Lan == 4 && conic.ArgumentOfPeriapsis == 5
            && conic.MeanAnomalyAtEpoch == 6 && conic.Epoch == 7 && conic.ValidFromUt == 8 && conic.ValidUntilUt == 90 && conic.BodyIndex == 3
            && conic.HasAttitude && conic.AttitudeUt == 11 && conic.Rotation.W == 0.4 && conic.AngularVelocity.Z == 3 && double.IsNaN(conic.RadiusM),
            "records: a conic and its attitude read back as published");
        Check(state.StateUt == 20 && state.Position.Z == 23 && state.Velocity.X == 24 && state.Velocity.Z == 26 && state.HasAcceleration && state.Acceleration.Y == 28
            && state.HasUncertainty && state.UncertaintyRadiusM == 31 && state.RateMps == 32 && state.AccelMps2 == 33 && state.SpeedCapMps == 34
            && state.Name == "Five" && !state.HasAttitude, "records: a state vector reads back as published");
        Check(surface.Latitude == 41 && surface.Longitude == 42 && surface.Altitude == 43 && surface.RadiusM == 44 && surface.Rotation.X == 0.5
            && refused.State == Kerbcast.CraftFixState.Refused && refused.RefusalCode == "code" && refused.RefusalText == "text" && refused.Name == null,
            "records: a surface point and a refusal read back as published");
    }
}
