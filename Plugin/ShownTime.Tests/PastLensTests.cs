using System;
using System.IO;
using System.Runtime.CompilerServices;
using Kerbcast;
using Kerbcast.Api;

/* Where a camera stood at a recorded instant, and what stops it being drawn. */
static partial class Program
{
    const double R = 6e5;

    static PartRecord At(uint pid, float y) => new PartRecord { Pid = pid, Name = "part", Py = y, Qw = 1, RadiusM = 1 };

    static HistoryState Flying(double ut, double x) => new HistoryState
    {
        Ut = ut, Body = 0, Position = new DVec3(x, 0, 0), Velocity = new DVec3(0, 2200, 0), Attitude = DQuat.FromRotationVector(new DVec3(0, 0, Math.PI / 2)),
    };

    static LightHistory NewHistory()
    {
        var h = new LightHistory { SystemDiameterM = 2.4e11 };
        h.SetBodies(new[] { new HistoryBody { Index = 0, Mu = 3.5e12, SoiRadius = 8.4e7, Radius = R } });
        h.SetKeep(1000);
        return h;
    }

    static void Fly(LightHistory h, uint pid, double ut, double x) => h.Sample(LightHistory.CraftKey(pid), Flying(ut, x), false, false);

    static bool Close(DVec3 a, DVec3 b, double tol) => (a - b).Magnitude <= tol;

    static void MountTests()
    {
        /* Craft 1 carries parts 10 to 12; at 200 part 12 leaves as craft 2, and at 300 craft 2 docks into craft 3. */
        var h = NewHistory();
        Fly(h, 1, 100, 8e5);
        h.SetComposition(1, 100, new[] { At(10, 0), At(11, 2), At(12, 4) }, 0, 1, 0);
        Fly(h, 3, 100, 9e5);
        h.SetComposition(3, 100, new[] { At(30, 0) }, 0, 0, 0);
        h.Split(1, 2, 200);
        Fly(h, 1, 200, 8e5);
        Fly(h, 2, 200, 8.1e5);
        h.SetComposition(1, 200.02, new[] { At(10, 0), At(11, 2) }, 0, 1, 0);
        h.SetComposition(2, 200.02, new[] { At(12, 0) }, 0, 0, 0);
        h.Merge(2, 3, 300);
        Fly(h, 3, 300, 9e5);
        h.SetComposition(3, 300.02, new[] { At(30, 0), At(12, 7) }, 0, 0, 0);
        Fly(h, 1, 400, 8e5);
        Fly(h, 3, 400, 9e5);

        Check(PastLens.Find(h, 1, 11, 150, out var m) == UndrawnReason.None && m.CraftPid == 1 && m.Part.Pid == 11, "mount: a part on its own craft");
        /* The root is turned a quarter about z, so the part's 1 m up from the centre of mass is 1 m along -x. */
        Check(Close(m.PartPosition, m.State.Position + new DVec3(-1, 0, 0), 1e-3) && DQuat.AngleBetween(m.PartRotation, m.State.Attitude) < 1e-3,
            "mount: it hangs from the centre of mass, turned with the craft");
        Check(PastLens.Find(h, 3, 12, 150, out m) == UndrawnReason.None && m.CraftPid == 1, "mount: a part now docked elsewhere is found on the craft it came off, two links back");
        Check(PastLens.Find(h, 3, 12, 250, out m) == UndrawnReason.None && m.CraftPid == 2, "mount: on the craft it flew as in between");
        Check(PastLens.Find(h, 3, 12, 350, out m) == UndrawnReason.None && m.CraftPid == 3 && m.Part.Py == 7, "mount: and on the one that has it now");
        Check(PastLens.Find(h, 1, 12, 250, out m) == UndrawnReason.None && m.CraftPid == 2, "mount: from the craft it left, forward");
        Check(PastLens.Find(h, 3, 12, 200, out _) == UndrawnReason.None && PastLens.Find(h, 3, 12, 300, out _) == UndrawnReason.None,
            "mount: at the instant of a split or a dock, before the parts are listed on the new craft, it is still found");
        Check(PastLens.Find(h, 1, 99, 150, out _) == UndrawnReason.PartAbsent, "mount: a part no such craft carried is absent");
        Check(PastLens.Find(h, 1, 10, 50, out _) == UndrawnReason.NoRecord, "mount: before the record starts there is no record");
        Check(PastLens.Find(h, 77, 10, 150, out _) == UndrawnReason.NoRecord && PastLens.Find(h, 1, 0, 150, out _) == UndrawnReason.NoRecord
            && PastLens.Find(null, 1, 10, 150, out _) == UndrawnReason.NoRecord && PastLens.Find(h, 1, 10, double.NaN, out _) == UndrawnReason.NoRecord,
            "mount: nor for an unknown craft, no part, no history or no time");

        /* The part is destroyed with its craft at 500; earlier instants stay. */
        h.Destroyed(3, 500, h.Generation);
        Check(PastLens.Find(h, 3, 12, 350, out m) == UndrawnReason.None && m.CraftPid == 3, "mount: a destroyed craft's part is still found where it was");
        Check(PastLens.Find(h, 3, 12, 600, out _) == UndrawnReason.PartAbsent, "mount: and on no craft after its end");

        /* The very same read answers DrawableAt every frame: it must leave the history as it was. */
        long bytes = h.Bytes, generation = h.Generation;
        PastLens.Find(h, 1, 11, 150, out _);
        Check(h.Bytes == bytes && h.Generation == generation, "mount: finding a part changes nothing");
        BreakupTests();
        ReuseTests();
    }

    /* Craft 5 comes apart over four ticks: 6 comes off it, 7 off 6, and the camera's part 53 dies on 7. */
    static void BreakupTests()
    {
        var h = NewHistory();
        Fly(h, 5, 100, 8e5);
        h.SetComposition(5, 100, new[] { At(50, 0), At(51, 2), At(52, 4), At(53, 6) }, 0, 1, 0);
        Fly(h, 5, 200, 8e5);
        h.Split(5, 6, 200);
        Fly(h, 6, 200.02, 8e5);
        h.SetComposition(5, 200.02, new[] { At(50, 0) }, 0, 0, 0);
        h.SetComposition(6, 200.02, new[] { At(51, 0), At(52, 2), At(53, 4) }, 0, 1, 0);
        h.Destroyed(5, 200.04, h.Generation);
        h.Split(6, 7, 200.06);
        Fly(h, 6, 200.08, 8e5);
        Fly(h, 7, 200.08, 8e5);
        h.SetComposition(6, 200.08, new[] { At(51, 0), At(52, 2) }, 0, 1, 0);
        h.SetComposition(7, 200.08, new[] { At(53, 0) }, 0, 0, 0);
        h.Destroyed(7, 200.12, h.Generation);
        Fly(h, 6, 300, 8e5);

        /* A camera names the craft its part was last on, so every earlier instant is reached from 7. */
        bool all = true;
        foreach (double ut in new[] { 100, 150, 200, 200.01, 200.02, 200.05, 200.06, 200.07, 200.08, 200.1, 200.12 })
            all &= PastLens.Find(h, 7, 53, ut, out var at) == UndrawnReason.None && at.Part.Pid == 53
                && at.CraftPid == (ut < 200.02 ? 5u : ut < 200.08 ? 6u : 7u);
        Check(all, "mount: a craft that comes apart over several ticks has the part at every instant, on the piece that carried it, to its last");
        Check(PastLens.Find(h, 7, 53, 200.14, out _) == UndrawnReason.PartAbsent && PastLens.Find(h, 7, 53, 250, out _) == UndrawnReason.PartAbsent,
            "mount: and on none after it, while other pieces fly on");
        Check(PastLens.Find(h, 5, 53, 200.1, out var m) == UndrawnReason.None && m.CraftPid == 7, "mount: a camera that never saw the pieces' ids finds it too");
    }

    /* A relaunch uses part ids again: craft 9 carries a part 10 that has nothing to do with craft 8's. */
    static void ReuseTests()
    {
        var h = NewHistory();
        Fly(h, 8, 100, 8e5);
        h.SetComposition(8, 100, new[] { At(10, 0), At(11, 2) }, 0, 1, 0);
        Fly(h, 8, 200, 8e5);
        h.Destroyed(8, 200, h.Generation);
        Fly(h, 9, 250, 9e5);
        h.SetComposition(9, 250, new[] { At(10, 0) }, 0, 0, 0);
        Fly(h, 9, 300, 9e5);
        Check(PastLens.Find(h, 8, 10, 150, out var m) == UndrawnReason.None && m.CraftPid == 8, "mount: the lost craft's part is found on it");
        Check(PastLens.Find(h, 8, 10, 275, out _) != UndrawnReason.None, "mount: and never on another craft whose part has the same id");
        Check(PastLens.Find(h, 9, 10, 275, out m) == UndrawnReason.None && m.CraftPid == 9, "mount: whose own camera finds it");

        /* Two craft dock, part and dock again. */
        Fly(h, 20, 400, 8e5);
        h.SetComposition(20, 400, new[] { At(200, 0) }, 0, 0, 0);
        Fly(h, 21, 400, 8e5);
        h.SetComposition(21, 400, new[] { At(210, 0) }, 0, 0, 0);
        h.Merge(21, 20, 410);
        Fly(h, 20, 410.02, 8e5);
        h.SetComposition(20, 410.02, new[] { At(200, 0), At(210, 3) }, 0, 1, 0);
        h.Split(20, 22, 420);
        Fly(h, 20, 420.02, 8e5);
        Fly(h, 22, 420.02, 8e5);
        h.SetComposition(20, 420.02, new[] { At(200, 0) }, 0, 0, 0);
        h.SetComposition(22, 420.02, new[] { At(210, 0) }, 0, 0, 0);
        h.Merge(22, 20, 430);
        Fly(h, 20, 430.02, 8e5);
        h.SetComposition(20, 430.02, new[] { At(200, 0), At(210, 5) }, 0, 1, 0);
        Fly(h, 20, 440, 8e5);
        bool all = true;
        foreach (var (ut, craft) in new[] { (405.0, 21u), (410.01, 20u), (415.0, 20u), (420.01, 20u), (425.0, 22u), (430.01, 20u), (435.0, 20u) })
            all &= PastLens.Find(h, 20, 210, ut, out m) == UndrawnReason.None && m.CraftPid == craft && m.Part.Pid == 210;
        Check(all, "mount: a part docked, undocked and docked again is found on each craft in turn, the handovers included");
    }

    static void AirTests()
    {
        Check(PastAir.Share(101.325, 101.325) == 1f && PastAir.Share(50, 100) == 0.5f && PastAir.Share(120, 100) == 1f, "air: its colour grows with the pressure, full at sea level and below it");
        Check(PastAir.Share(0, 100) == 0f && PastAir.Share(1, 0) == 0f && PastAir.Share(double.NaN, 100) == 0f, "air: none of it where there is none");
        Check(PastAir.SkyMod(new[] { "Kerbcast", "Scatterer" }) == "Scatterer" && PastAir.SkyMod(new[] { "EVEManager" }) != null && PastAir.SkyMod(new[] { "ShaderLoader" }) != null, "air: Scatterer and EVE draw a sky of their own");
        Check(PastAir.SkyMod(new[] { "Assembly-CSharp", "Kerbcast", "Kerbalism" }) == null, "air: nothing else is taken for them");
    }

    static void GroundTests()
    {
        const double air = 70000, terrain = R + 7000, far = 750000, stockTo = 160000;
        (UndrawnReason, bool) At(double altitude, HistoryKind kind = HistoryKind.Conic, double ground = terrain, double atmosphere = air, bool airDrawn = false) =>
            (PastLens.Ground(kind, R + altitude, R, atmosphere, airDrawn, ground, far, stockTo, out bool needs), needs);
        const UndrawnReason fine = UndrawnReason.None, inAir = UndrawnReason.InAtmosphere;
        Check(At(200000) == (fine, false), "ground: high above, the sphere is enough");
        Check(At(100000) == (fine, true), "ground: within the altitude stock draws the ground to, the real ground is needed");
        Check(At(1e7) == (fine, false), "ground: far out it is not");
        Check(At(2e5, HistoryKind.Surface) == (fine, true), "ground: a craft at rest on the ground needs it whatever its numbers");
        Check(At(10, atmosphere: 0) == (fine, true) && At(-2, HistoryKind.Surface, atmosphere: 0) == (fine, true), "ground: without air, low flight, a crash and a landed craft are drawn over it");
        Check(At(10, HistoryKind.Surface).Item1 == inAir && At(50000).Item1 == inAir, "ground: in air that cannot be drawn, the air is what stops them");
        Check(At(10, HistoryKind.Surface, airDrawn: true) == (fine, true) && At(50000, airDrawn: true) == (fine, true) && At(50000, ground: 0, airDrawn: true) == (fine, false),
            "ground: in air that can, landed, coming down and coasting are drawn, over the ground there is");
        Check(At(50000, ground: 0) == (inAir, false) && At(70001, ground: 0) == (fine, false), "ground: over a body with no local ground, its air decides");
        Check(At(100, ground: 0, atmosphere: 0) == (fine, false), "ground: and with neither, nothing");
        Check(PastLens.Ground(HistoryKind.Conic, double.NaN, R, air, false, terrain, far, stockTo, out _) == UndrawnReason.NoRecord, "ground: an eye that is nowhere has no record");
        /* The far plane matters only below stock's altitude. */
        Check(PastLens.Ground(HistoryKind.Conic, R + 100000, R, air, false, terrain, 50000, stockTo, out bool low) == fine && !low, "ground: out of the local layers' reach there is none to draw");
    }

    /* The terrain gate for a past eye and the live one part ways in one place, and the past one never asks whether the ground is loaded. */
    static void GateSourceTests([CallerFilePath] string here = null)
    {
        string dir = Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast");
        string lens = File.ReadAllText(Path.Combine(dir, "PastLens.cs"));
        Check(!lens.Contains("isActive"), "ground: the past gate never reads whether terrain is loaded");
        string pass = File.ReadAllText(Path.Combine(dir, "PicturePass.cs"));
        const string live = "            if (pqs == null || !pqs.isActive) return false;\n"
            + "            double far = _nativeFar != null ? _nativeFar() : View != null ? View.farClipPlane : 0;\n"
            + "            double distance = (eye - ToD(b.position)).Magnitude;\n"
            + "            return FarTerrain.SeenAsStock(distance, Math.Max(b.Radius, pqs.radiusMax), far, distance - b.Radius, StockTerrainTo(pqs));\n";
        Check(pass.Contains(live), "ground: and a live lens's test is as it was");
        string judge = Between(pass, "private UndrawnReason Stand(", "\n        }\n") + Between(pass, "private UndrawnReason Judge(", "\n        }\n");
        Check(judge.Contains("PastLens.Ground(") && judge.Contains("Stand(camera, ut"), "ground: the draw asks it");
        Check(judge.Length > 0 && !judge.Contains("isActive") && !judge.Contains("TerrainLocal"), "ground: the draw's own gate does not either");
        Check(judge.Contains("StockTerrainTo(pqs, false)") && !judge.Contains("StockTerrainTo(pqs)"), "ground: nor whether the space center holds the terrain on");
        Check(Between(pass, "public UndrawnReason DrawableAt(", "\n        }\n").Contains("Judge(") && Between(pass, "public UndrawnReason PlacePast(", "\n        }\n").Contains("Judge("),
            "ground: DrawableAt and the draw share it");
        string shown = File.ReadAllText(Path.Combine(dir, "KerbcastCameraShown.cs"));
        string begin = Between(shown, "private UndrawnReason BeginPast(", "\n        }\n");
        int stands = begin.IndexOf("if (!GroundReady()) return UndrawnReason.NearTerrain;", StringComparison.Ordinal);
        Check(stands > 0 && stands < begin.IndexOf("PastLight.Hold", StringComparison.Ordinal), "ground: a frame with no ground to stand on is given up before anything is drawn");
        Check(Between(shown, "private void PlaceGround(", "\n        }\n").Contains("if (!Picture.NeedsGround) return;"), "ground: and none is drawn where the sphere is enough");
    }

    /*
     * Builds a lens and what it sees as the picture does, a body far from
     * Unity's origin with both hanging from it in doubles, and compares the
     * floats Unity is given with the separation worked out without the
     * distance in it.
     */
    static void LocalTests()
    {
        var random = new Random(11);
        double Unit() => random.NextDouble() * 2 - 1;
        DVec3 Direction()
        {
            while (true)
            {
                var v = new DVec3(Unit(), Unit(), Unit());
                if (v.Magnitude > 0.1) return v.Normalized;
            }
        }
        float worldError = 0;
        foreach (double far in new[] { 4.0e6, 1.0e11 })
        {
            double worst = 0;
            for (int i = 0; i < 20000; i++)
            {
                var body = Direction() * far;
                var turn = DQuat.FromRotationVector(Direction() * (3 * random.NextDouble()));
                var craft = Direction() * (6.0e5 + 2.0e6 * random.NextDouble());
                var camera = Direction() * (30 * random.NextDouble());
                var other = Direction() * (1000 * random.NextDouble());
                var eye = body + turn.Rotate(craft + camera);
                foreach (var at in new[] { default(DVec3), other })
                {
                    var place = PastLens.Local(eye, body + turn.Rotate(craft + at), out double scale);
                    var given = new DVec3((float)place.X, (float)place.Y, (float)place.Z);
                    worst = Math.Max(worst, (given - turn.Rotate(at - camera)).Magnitude);
                    if (scale != 1) worst = double.PositiveInfinity;
                }
                if (far < 1e10)
                {
                    float x = (float)eye.X;
                    worldError = Math.Max(worldError, (float)Math.Abs(x - eye.X));
                }
            }
            Check(worst < 1e-3, $"local: with the lens {far / 1000:N0} km from the origin a craft within a kilometre is placed to {worst * 1000:F3} mm");
        }
        Check(worldError > 0.1f, $"local: where handing Unity the true place would have been out by {worldError:F2} m");

        /* Beyond the stand-ins' own reach: on the same ray, shrunk to the same angle. */
        var lens = new DVec3(1e11, -3e10, 2e9);
        var ray = new DVec3(1, 2, -2).Normalized;
        var near = PastLens.Local(lens, lens + ray * 5e6, out double shrunk);
        Check(Math.Abs(near.Magnitude - PictureBoundary.ProxyM) < 1e-3 && Math.Abs(shrunk - PictureBoundary.ProxyM / 5e6) < 1e-9
            && (near.Normalized - ray).Magnitude < 1e-9, "local: a craft past the stand-ins' reach is on its true ray at the same size");
        Check(PastLens.Local(lens, lens, out shrunk).Magnitude == 0 && shrunk == 1, "local: the lens is the origin");
    }

    /* How a body looks from a lens, as the angle it is off its true direction and off its true size, in pixels of a 5 degree picture. */
    static double PixelsOut(DVec3 seen, DVec3 lens, DVec3 truly, double radius, double inverse)
    {
        const double PixelRad = 5 * Math.PI / 180 / 1080;
        var at = seen - lens;
        double aside = 2 * Math.Asin(Math.Min(1, (at.Normalized - truly.Normalized).Magnitude / 2));
        double size = 2 * Math.Abs(Math.Asin(radius * inverse / at.Magnitude) - Math.Asin(radius / truly.Magnitude));
        return Math.Max(aside, size) / PixelRad;
    }

    static DVec3 ToFloats(DVec3 v) => new DVec3((float)v.X, (float)v.Y, (float)v.Z);

    static void ScaledTests()
    {
        const double Radius = 600000, Altitude = 700000;
        double inverse = 1f / 6000f;
        var random = new Random(23);
        double Unit() => random.NextDouble() * 2 - 1;
        double worst = 0, before = 0;
        for (int i = 0; i < 20000; i++)
        {
            var body = new DVec3(Unit(), Unit(), Unit()).Normalized * 1e11;
            var toBody = new DVec3(Unit(), Unit(), Unit()).Normalized * (Radius + Altitude);
            var lens = body - toBody;
            /* Stock's own sum, the offset taken from it last (ScaledSpace.LocalToScaledSpace). */
            var offset = PastLens.ScaledOffset(lens, inverse);
            var eye = ToFloats(lens * inverse - offset);
            worst = Math.Max(worst, PixelsOut(ToFloats(body * inverse - offset), eye, toBody, Radius, inverse));
            before = Math.Max(before, PixelsOut(ToFloats(body * inverse), ToFloats(lens * inverse), toBody, Radius, inverse));
        }
        Check(worst < 0.002, $"scaled: a body seen from 700 km up, 100 million km from the origin, is right to {worst:F5} pixels in a 5 degree picture");
        Check(before > 10, $"scaled: where stock's own space would have it {before:F0} pixels out");
    }

    sealed class Thing
    {
        public float X, Y, Z;
        public int Writes;
        public bool Stuck;
    }

    static void HeldTests()
    {
        var random = new Random(5);
        var held = new Held<Thing, (float, float, float)>((t, v) =>
        {
            t.Writes++;
            if (t.Stuck) throw new InvalidOperationException("stuck");
            (t.X, t.Y, t.Z) = v;
        });
        var things = new Thing[17];
        var was = new (float, float, float)[things.Length];
        for (int i = 0; i < things.Length; i++)
        {
            things[i] = new Thing { X = (float)(random.NextDouble() * 1.7e7), Y = (float)random.NextDouble(), Z = -0f };
            was[i] = (things[i].X, things[i].Y, things[i].Z);
        }
        bool Same(int i) => BitConverter.SingleToInt32Bits(things[i].X) == BitConverter.SingleToInt32Bits(was[i].Item1)
            && BitConverter.SingleToInt32Bits(things[i].Y) == BitConverter.SingleToInt32Bits(was[i].Item2)
            && BitConverter.SingleToInt32Bits(things[i].Z) == BitConverter.SingleToInt32Bits(was[i].Item3);
        bool same = true;
        for (int frame = 0; frame < 20000; frame++)
        {
            try
            {
                int stop = frame % 3 == 0 ? random.Next(things.Length) : -1;
                for (int i = 0; i < things.Length; i++)
                {
                    if (i == stop) throw new TimeoutException();
                    var t = things[i];
                    held.Hold(t, (t.X, t.Y, t.Z), ((float)(t.X - 1.7e7 * random.NextDouble()), t.Y * 3, 1));
                    /* Changed twice in a frame, as a body is when it is shifted and then put at its instant. */
                    if (i % 2 == 0) held.Hold(t, (t.X, t.Y, t.Z), (t.X + 1, 0, 0));
                }
            }
            catch (TimeoutException) { }
            finally { held.Restore(); }
            for (int i = 0; i < things.Length; i++) same &= Same(i);
        }
        Check(same && held.Count == 0, "held: after 20,000 frames, a third of them cut short by a throw, every value is bit for bit as it was");

        int writes = things[0].Writes;
        Check(!held.Hold(things[0], was[0], was[0]) && things[0].Writes == writes && held.Count == 0, "held: a change to the value already there is not written");

        for (int i = 0; i < things.Length; i++) held.Hold(things[i], was[i], (1, 2, 3));
        things[8].Stuck = true;
        bool threw = false;
        try { held.Restore(); }
        catch (InvalidOperationException) { threw = true; }
        bool rest = true;
        for (int i = 0; i < things.Length; i++) rest &= i == 8 || Same(i);
        Check(threw && rest && held.Count == 0, "held: one that cannot be put back is reported and stops none of the others");
    }

    static void ScaledSourceTests([CallerFilePath] string here = null)
    {
        string dir = Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast");
        string pass = File.ReadAllText(Path.Combine(dir, "PicturePass.cs"));
        string before = Between(pass, "public void BeforeScaledLayer()", "\n        }\n");
        string after = Between(pass, "public void AfterScaledLayer()", "\n        }\n");
        Check(before.Contains("bool apart = lens.Past && !lens.InScene;") && before.Contains("if (apart) ShiftTo(lens, bodies);") && before.Contains("if (apart) FollowShift(lens);")
            && Occurrences(pass, "_shift.Begin(") == 1 && Occurrences(pass, "_shift.Follow(") == 1 && Occurrences(pass, " ShiftTo(") == 2,
            "scaled: only a past lens drawn apart from the scene moves scaled space");
        Check(after.Contains("finally { EndShift(); }") && after.IndexOf("RestoreScaled()", StringComparison.Ordinal) < after.IndexOf("EndShift()", StringComparison.Ordinal),
            "scaled: and it is put back last, whatever threw");
        foreach (var file in Directory.GetFiles(dir, "*.cs"))
            if (Path.GetFileName(file) != "ScaledShift.cs" && Path.GetFileName(file) != "PicturePass.cs" && File.ReadAllText(file).Contains("ScaledShift"))
                Check(false, $"scaled: {Path.GetFileName(file)} does not touch it");
    }

    /* A past frame's local layers are drawn by cameras of their own: these hold that apart from everything live. */
    static void LayerSourceTests([CallerFilePath] string here = null)
    {
        string dir = Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast");
        string Read(string file) => File.ReadAllText(Path.Combine(dir, file));
        string camera = Read("KerbcastCamera.cs"), shown = Read("KerbcastCameraShown.cs"), layers = Read("PastLayers.cs");
        string frame = Between(camera, "private bool RenderFrame(", "\n        }\n");
        int past = frame.IndexOf("if (apart) RenderPastLocal(", StringComparison.Ordinal);
        int fx = frame.IndexOf("_fxHost", StringComparison.Ordinal);
        int other = past > 0 ? frame.IndexOf("\n                    else\n", past, StringComparison.Ordinal) : -1;
        Check(past > 0 && other > past && fx > other, "layers: a past frame drawn apart takes its own local render, and only the other one runs the effects");
        Check(frame.Contains("bool apart = past && Rig == null;"), "layers: a command camera's past frame is drawn through the live layers");
        string local = Between(shown, "private void RenderPastLocal(", "\n        }\n");
        Check(local.Length > 0 && !local.Contains("_fxHost") && !local.Contains("PerFrame") && !local.Contains("_nearCam.Render") && !local.Contains("_farCam.Render"),
            "layers: which never renders the live cameras nor drives an effect or a mod");
        Check(Occurrences(camera + shown, "new FxHost(") == 1 && camera.Contains("new FxHost(_nearCam)") && !layers.Contains("FxHost") && !layers.Contains("AddCommandBuffer"),
            "layers: effects attach to the live near camera alone");
        Check(layers.Contains("\"_LightDirection0\"") && layers.Contains("\"_FXDepthMap\"")
            && layers.Contains("_haze.Begin(body, altitudeM)") && layers.Contains("_haze.End()"),
            "layers: and the active craft's plasma inputs are held neutral, and the haze is the past lens's");
        string haze = Read("PastHaze.cs");
        string sets = Between(haze, "public void Begin(", "\n        }\n"), restores = Between(haze, "public void End(", "\n        }\n");
        bool both = true;
        foreach (var id in new[] { "AltitudeId", "DensityId", "GlobalDensityId", "FallOffId", "DepthId" })
            both &= sets.Contains($"SetGlobalFloat({id},") && restores.Contains($"SetGlobalFloat({id},");
        Check(both && !haze.Contains("currentMainBody"), "layers: every haze input set for the past lens is put back, and none is the active craft's");
        foreach (var mod in new[] { "Integrations/DeferredIntegration.cs", "Integrations/EVEIntegration.cs", "Integrations/ScattererIntegration.cs", "Integrations/ParallaxIntegration.cs" })
            Check(Read(mod).Contains("public bool FinishedImageOnly => false;"), $"layers: {Path.GetFileNameWithoutExtension(mod)} stays off a past frame's cameras");
        Check(layers.Contains("finally") && Between(layers, "public void End()", "\n        }\n").Contains("finally"), "layers: everything held is put back in a finally");
    }

    static int Occurrences(string text, string what)
    {
        int n = 0;
        for (int i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }

    static string Between(string text, string from, string to)
    {
        int a = text.IndexOf(from, StringComparison.Ordinal);
        if (a < 0) return "";
        int b = text.IndexOf(to, a, StringComparison.Ordinal);
        return b < 0 ? "" : text.Substring(a, b - a);
    }

    static bool SameBits(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
    static bool SameBits(DQuat a, DQuat b) => SameBits(a.X, b.X) && SameBits(a.Y, b.Y) && SameBits(a.Z, b.Z) && SameBits(a.W, b.W);

    static void TurnTests()
    {
        var random = new Random(7);
        bool same = true;
        for (int i = 0; i < 2000 && same; i++)
        {
            double x = random.NextDouble() - 0.5, y = i % 5 == 0 ? 0 : random.NextDouble() - 0.5, z = i % 7 == 0 ? -0.0 : random.NextDouble() - 0.5, w = random.NextDouble();
            var today = new DQuat(x, y, z, w).Conjugate;
            var toWorld = PastLens.PresentToWorld(x, y, z, w);
            same = SameBits(toWorld.Conjugate, today) && SameBits(toWorld, today.Conjugate);
        }
        Check(same, "turn: a present lens reads the planetarium's rotation, both ways, bit for bit");

        var planetarium = DQuat.FromRotationVector(new DVec3(0.1, 0.9, -0.3));
        Check(SameBits(PastLens.BodyTurn(default, 1000, 900), DQuat.Identity), "turn: a body that does not spin turns nothing");
        /* A point fixed to the spinning body: its past place in the ring, drawn through the turn, is where it is now. */
        var spin = planetarium.Rotate(new DVec3(0, 2.9e-4, 0));
        var turn = PastLens.BodyTurn(spin, 1000, 400);
        var toWorldPast = PastLens.PastToWorld(planetarium, turn);
        var now = new DVec3(4e5, 2e5, 1e5);
        var ringNow = planetarium.Conjugate.Rotate(now);
        var ringThen = DQuat.FromRotationVector(new DVec3(0, 2.9e-4, 0) * -600).Rotate(ringNow);
        Check(Close(toWorldPast.Rotate(ringThen), now, 1e-6), "turn: the ground a past picture was over lands on the ground as it stands now");
        Check(Close(turn.Conjugate.Rotate(toWorldPast.Rotate(ringThen)), planetarium.Rotate(ringThen), 1e-6), "turn: and turned back the picture is square with the sky");
    }

    /* Sun 0, a planet 1 on a straight line and its moon 2 on another. */
    struct Line : IBodyTree
    {
        public bool Broken;
        public bool TryParent(int body, out int parent)
        {
            parent = body - 1;
            return body > 0;
        }
        public bool TryOffset(int body, double ut, out DVec3 offset)
        {
            offset = body == 1 ? new DVec3(1.36e10, 9000 * ut, 0) : new DVec3(0, 0, 1.2e7 + 500 * ut);
            return !Broken || body != 1;
        }
    }

    static void AncestorTests()
    {
        var tree = new Line();
        var centres = new DVec3[4];
        var has = new bool[4];
        var toWorld = DQuat.FromRotationVector(new DVec3(0, 0.4, 0));
        var at = new DVec3(10, 20, 30);
        Check(PastLens.AncestorCentres(ref tree, 2, at, toWorld, 900, centres, has) && has[0] && has[1] && has[2] && !has[3], "bodies: every body above the lens's is placed, and no other");
        Check(centres[2].Equals(at) || Close(centres[2], at, 0), "bodies: the lens's own body stays where it is");
        tree.TryOffset(2, 900, out var moon);
        tree.TryOffset(1, 900, out var planet);
        Check(Close(centres[2] - centres[1], toWorld.Rotate(moon), 1e-3) && Close(centres[1] - centres[0], toWorld.Rotate(planet), 1e-3), "bodies: each stands as it did about the one above at the instant shown");
        tree.Broken = true;
        Check(!PastLens.AncestorCentres(ref tree, 2, at, toWorld, 900, centres, new bool[4]), "bodies: one that cannot be read leaves nothing drawable");
        Check(!PastLens.AncestorCentres(ref tree, 9, at, toWorld, 900, centres, has), "bodies: nor can a body that is not there");
    }

    /* Kerbin about the Sun in the ring's frame, which does not turn: a near circle, slow enough over a few minutes to read the drift against. */
    struct Orbiting : IBodyTree
    {
        public DQuat Planetarium;
        public bool TryParent(int body, out int parent)
        {
            parent = 0;
            return body == 1;
        }
        /* As KeplerBodyTree gives it: stock's offset in the present world's axes, turned back into the ring's. */
        public bool TryOffset(int body, double ut, out DVec3 offset)
        {
            double a = 3.14 + 2 * Math.PI / 9203545 * ut;
            var world = Planetarium.Rotate(new DVec3(1.36e10 * Math.Cos(a), 0, 1.36e10 * Math.Sin(a)));
            offset = Planetarium.Conjugate.Rotate(world);
            return body == 1;
        }
    }

    /*
     * A recorded instant placed from two presents 200 s apart, with the
     * planetarium turning with Kerbin as it does near the ground: the lens,
     * the Sun and the stars it shows must not move against one another.
     */
    static void SkyTests()
    {
        const double Ut = 127495.38, Rate = 2 * Math.PI / 21549.425;
        var spinRing = new DVec3(0, -Rate, 0);
        var lensRing = new DVec3(581627, -1000, -152114);
        var attitude = DQuat.FromRotationVector(new DVec3(0.3, -1.1, 0.4));
        var star = new DVec3(0.2, 0.9, -0.4).Normalized;
        DVec3 sunSeen = default, starSeen = default, presentSunSeen = default;
        double sunMoved = 0, starMoved = 0, presentMoved = 0, firstNow = 0;
        foreach (double now in new[] { Ut + 700, Ut + 900 })
        {
            /* Stock's world below the inverse-rotation height turns with Kerbin. */
            var planetarium = DQuat.FromRotationVector(spinRing * -now);
            var tree = new Orbiting { Planetarium = planetarium };
            var turn = PastLens.BodyTurn(planetarium.Rotate(spinRing), now, Ut);
            var toWorld = PastLens.PastToWorld(planetarium, turn);
            var kerbin = new DVec3(3e4, -2e3, 7e3);
            var centres = new DVec3[2];
            var has = new bool[2];
            PastLens.AncestorCentres(ref tree, 1, kerbin, toWorld, Ut, centres, has);
            var lens = kerbin + toWorld.Rotate(lensRing);
            var look = (toWorld * attitude).Normalized;
            var sun = look.Conjugate.Rotate((centres[0] - lens).Normalized);
            /* The galaxy camera turns back by the body's turn, and stock's sky turns with the planetarium. */
            var galaxy = (turn.Conjugate * look).Normalized;
            var stars = galaxy.Conjugate.Rotate(planetarium.Rotate(star));
            /* Where stock aims the Sun's flare: the present Sun from the present Kerbin. */
            tree.TryOffset(1, now, out var kerbinNow);
            var presentSun = look.Conjugate.Rotate(planetarium.Rotate(kerbinNow * -1).Normalized);
            if (firstNow == 0)
            {
                firstNow = now;
                sunSeen = sun;
                starSeen = stars;
                presentSunSeen = presentSun;
                continue;
            }
            sunMoved = Math.Acos(Math.Min(1, DVec3.Dot(sun, sunSeen))) * 180 / Math.PI;
            starMoved = Math.Acos(Math.Min(1, DVec3.Dot(stars, starSeen))) * 180 / Math.PI;
            presentMoved = Math.Acos(Math.Min(1, DVec3.Dot(presentSun, presentSunSeen))) * 180 / Math.PI;
        }
        double turned = Rate * 200 * 180 / Math.PI;
        Check(sunMoved < 1e-4 && starMoved < 1e-4, $"sky: the Sun and the stars stand still against the lens however far behind the present it is ({sunMoved:E1}, {starMoved:E1} deg)");
        Check(Math.Abs(presentMoved - turned) < 0.01,
            $"sky: the present's own Sun drifts by the body's turn ({presentMoved:F3} deg against {turned:F3}), so the flare is aimed at the Sun drawn, never stock's");
    }

    static void DayTests()
    {
        var up = new DVec3(1, 0, 0);
        double Day(double altitude, double elevationDeg)
        {
            double e = elevationDeg * Math.PI / 180;
            return PastLens.DayLight(altitude, R, up, new DVec3(-Math.Sin(e), -Math.Cos(e), 0), 0, 0.1);
        }
        Check(Day(0, 45) == 1 && Day(0, 0.001) == 1, "light: full by day");
        Check(Day(0, -45) == 0, "light: none by night");
        Check(Near(Day(0, -Math.Asin(0.05) * 180 / Math.PI), 0.5, 1e-9), "light: half way through dusk, half");
        double dip = Math.Acos(R / (R + 2e5)) * 180 / Math.PI;
        Check(Day(2e5, -dip + 1) == 1 && Day(2e5, -dip - 10) == 0, "light: from high up the Sun sets at the horizon's dip");

        var centre = new DVec3(0, 0, 0);
        var eye = new DVec3(1e6, 0, 0);
        Check(PastLens.Behind(eye, new DVec3(-1e10, 0, 0), centre, R) && !PastLens.Behind(eye, new DVec3(1e10, 0, 0), centre, R)
            && !PastLens.Behind(eye, new DVec3(0, 1e10, 0), centre, R), "light: a body hides the Sun only from behind it");
    }
}
