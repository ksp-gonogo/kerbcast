using System;
using System.Collections.Generic;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}
bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;

const uint Cam = 7;

/* ---- a camera that slews, holds and zooms ---- */
{
    var h = new AimHistory();
    var cam = new object();
    float Yaw(double t) => (float)Math.Min(40, Math.Max(0, (t - 1010) * 25));
    float Fov(double t) => t < 1100 ? 60 : (float)Math.Max(10, 60 - (t - 1100) * 20);
    for (int i = 0; i <= 200 * 60; i++) h.Observe(Cam, cam, 1000 + i / 60.0, Yaw(1000 + i / 60.0), -5, Fov(1000 + i / 60.0));
    double worst = 0;
    for (double t = 1000; t <= 1200; t += 0.013)
    {
        if (!h.TryAimAt(Cam, t, out var aim)) { worst = 999; break; }
        worst = Math.Max(worst, Math.Max(Math.Abs(aim.Yaw - Yaw(t)), Math.Abs(aim.Fov - Fov(t)) / 5));
    }
    Check(worst < 0.5 && h.CornerCount <= 10, $"200 s at 60 a second with a slew and a zoom reads back ({worst:F2} deg off at most, {h.CornerCount} corners)");
    Check(!h.TryAimAt(Cam, 999.9, out _), "before the first aim there is none");
    Check(!h.TryAimAt(8, 1100, out _), "a camera never recorded has none");
    Check(h.TryAimAt(Cam, 1200.5, out var now) && now.Fov == 10, "a camera still recording stands at its last aim");
}

/* ---- torn down and built again under the same id ---- */
{
    var h = new AimHistory();
    object first = new object(), second = new object(), third = new object();
    for (int i = 0; i <= 100; i++) h.Observe(Cam, first, 100 + i * 0.1, 30, 10, 45);
    h.End(Cam, first);
    Check(h.TryAimAt(Cam, 105, out var a) && a.Yaw == 30 && a.Pitch == 10 && a.Fov == 45, "the aim outlives the camera");
    Check(h.TryAimAt(Cam, 150, out a) && a.Yaw == 30 && a.Fov == 45, "after it is gone nobody can turn it, so it holds its last aim");
    for (int i = 0; i <= 100; i++) h.Observe(Cam, second, 200 + i * 0.1, 0, 0, 60);
    Check(h.TryAimAt(Cam, 105, out a) && a.Yaw == 30, "built again, its earlier aim is still there");
    Check(h.TryAimAt(Cam, 150, out a) && a.Yaw == 30 && a.Pitch == 10 && a.Fov == 45 && h.TryAimAt(Cam, 199.99, out a) && a.Yaw == 30 && a.Fov == 45,
        "between the two the last aim before the gap holds, not the new camera's");
    Check(h.TryAimAt(Cam, 200, out a) && a.Yaw == 0 && a.Fov == 60 && h.CameraCount == 1, "the new camera's aim starts with it, under the same id");
    /* The replacement is built before the old one is disposed. */
    h.Observe(Cam, third, 211, 12, 0, 60);
    h.End(Cam, second);
    h.Observe(Cam, third, 212, 12, 0, 60);
    Check(h.TryAimAt(Cam, 211.5, out a) && a.Yaw == 12 && h.TryAimAt(Cam, 213, out _), "an old camera disposed late does not end its replacement's record");
    h.Trim(205);
    Check(!h.TryAimAt(Cam, 105, out _) && !h.TryAimAt(Cam, 199.99, out _) && h.TryAimAt(Cam, 205, out a) && a.Yaw == 0, "a stretch older than the horizon goes");
    h.End(Cam, third);
    h.Trim(1000);
    Check(h.CameraCount == 1 && h.CornerCount == 1 && h.TryAimAt(Cam, 1500, out a) && a.Yaw == 12, "a camera gone for longer than the horizon keeps its last aim in one corner");
}

/* ---- held for longer than the horizon ---- */
{
    var h = new AimHistory();
    var cam = new object();
    for (int i = 0; i <= 10000; i++)
    {
        h.Observe(Cam, cam, i, 15, 3, 30);
        if (i % 5 == 0) h.Trim(i - 3000);
    }
    Check(h.TryAimAt(Cam, 7000, out var a) && a.Yaw == 15 && h.CornerCount == 2, "an aim that has not moved since before the horizon is still known, for two corners");
}

/* ---- time going back ---- */
{
    var h = new AimHistory();
    object cam = new object(), gone = new object();
    for (int i = 0; i <= 1000; i++) h.Observe(Cam, cam, i * 0.1, i * 0.05f, 0, 60);
    h.Observe(9, gone, 10, 1, 1, 60);
    h.Observe(9, gone, 80, 1, 1, 60);
    h.End(9, gone);
    h.Observe(10, gone, 60, 1, 1, 60);
    h.Rewind(50);
    Check(h.TryAimAt(Cam, 49.9, out var a) && Near(a.Yaw, 24.95, 0.1) && h.TryAimAt(Cam, 60, out a) && Near(a.Yaw, 25, 0.1), "a rewind drops the aims after it, and the aim it stops at holds");
    Check(h.TryAimAt(9, 60, out a) && a.Yaw == 1 && h.CameraCount == 2, "a camera not built at the time holds its aim, one not yet built goes");
    h.Observe(Cam, cam, 50.1, -20, 0, 60);
    Check(h.TryAimAt(Cam, 50.2, out a) && a.Yaw == -20 && h.TryAimAt(Cam, 49.9, out a) && Near(a.Yaw, 24.95, 0.1), "the camera goes on from there");
    h.Observe(Cam, cam, 49, 99, 0, 60);
    Check(h.TryAimAt(Cam, 50.2, out a) && a.Yaw == -20, "an aim older than the newest is ignored");
}

/* ---- a quickload while the camera's craft is not flown ---- */
{
    var h = new AimHistory();
    object before = new object(), after = new object();
    h.Observe(Cam, before, 100, 60, 0, 60);
    h.Observe(Cam, before, 110, 60, 0, 60);
    h.End(Cam, before);
    h.Rewind(300);
    Check(h.TryAimAt(Cam, 250, out var a) && a.Yaw == 60 && a.Fov == 60, "a rewind after the camera went away keeps the aim it left behind");
    h.Observe(Cam, after, 300.02, 0, 0, 70);
    Check(h.TryAimAt(Cam, 299, out a) && a.Yaw == 60 && h.TryAimAt(Cam, 301, out a) && a.Yaw == 0 && a.Fov == 70, "the camera built after the load takes over at its first aim");
}

/* ---- never still, for 50 minutes ---- */
{
    var h = new AimHistory();
    var cam = new object();
    var rng = new Random(5);
    const int Hz = 60, Seconds = 3000;
    var yaws = new float[Hz * Seconds + 1];
    double y = 0, target = 0;
    for (int i = 0; i < yaws.Length; i++)
    {
        if (i % (Hz * 2) == 0) target = rng.NextDouble() * 120 - 60;
        y += Math.Max(-25.0 / Hz, Math.Min(25.0 / Hz, target - y));
        yaws[i] = (float)y;
        h.Observe(Cam, cam, i / (double)Hz, yaws[i], 0, 60);
    }
    double worst = 0;
    bool whole = true;
    for (int i = 0; i < yaws.Length; i += 7)
    {
        if (!h.TryAimAt(Cam, i / (double)Hz, out var a)) { whole = false; break; }
        worst = Math.Max(worst, Math.Abs(a.Yaw - yaws[i]));
    }
    Check(whole && worst < 0.5 && h.CornerCount <= AimHistory.MaxCorners, $"a camera thrown about every 2 s for 50 min keeps its whole span in {h.CornerCount} corners ({worst:F1} deg off at most)");

    var tracking = new AimHistory();
    for (int i = 0; i < yaws.Length; i++)
        tracking.Observe(Cam, cam, i / (double)Hz, (float)(60 * Math.Sin(i / (double)Hz / 200)), (float)(20 * Math.Cos(i / (double)Hz / 130)), 5);
    worst = 0;
    for (int i = 0; i < yaws.Length; i += 7)
    {
        tracking.TryAimAt(Cam, i / (double)Hz, out var a);
        worst = Math.Max(worst, Math.Abs(a.Yaw - 60 * Math.Sin(i / (double)Hz / 200)));
    }
    Check(worst < 0.03, $"one that tracks smoothly for 50 min stays within a fraction of its 5 degree view ({worst:F3} deg, {tracking.CornerCount} corners)");

    var shaky = new AimHistory();
    var shook = new float[yaws.Length];
    for (int i = 0; i < yaws.Length; i++)
    {
        shook[i] = (float)(60 * Math.Sin(i / (double)Hz / 200) + rng.NextDouble() * 0.4 - 0.2);
        shaky.Observe(Cam, cam, i / (double)Hz, shook[i], 0, 60);
    }
    worst = 0;
    whole = true;
    for (int i = 0; i < yaws.Length; i += 7)
    {
        whole &= shaky.TryAimAt(Cam, i / (double)Hz, out var a);
        worst = Math.Max(worst, Math.Abs(a.Yaw - shook[i]));
    }
    Check(whole && worst < 2 && shaky.CornerCount <= AimHistory.MaxCorners, $"one that shakes on every frame for 50 min fits too, a little coarser ({worst:F2} deg, {shaky.CornerCount} corners)");

    var many = new AimHistory();
    for (uint c = 0; c < 500; c++) many.Observe(c, cam, c, 0, 0, 60);
    Check(many.CameraCount == AimHistory.MaxCameras && many.TryAimAt(499, 499, out _) && !many.TryAimAt(0, 0, out _), "past the camera limit the one longest unseen goes");

    for (int i = 0; i < 2000; i++) h.Observe(Cam, cam, 4000 + i * 0.01, (float)Math.Sin(i), 0, 60);
    long before = GC.GetAllocatedBytesForCurrentThread();
    var held = new AimHistory();
    held.Observe(Cam, cam, 0, 1, 2, 60);
    held.Observe(Cam, cam, 1, 1, 2, 60);
    before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 2; i < 100000; i++) held.Observe(Cam, cam, i, i * 0.001f, 2, 60);
    Check(GC.GetAllocatedBytesForCurrentThread() == before, "a frame's aim allocates nothing");
}

/* ---- part looks ---- */
{
    var p = new PartStateHistory();
    bool Look(double ut, out float v)
    {
        double from = double.NegativeInfinity, until = double.PositiveInfinity;
        return p.TryRead(5, 1, StateChannel.Look, ut, out v, ref from, ref until);
    }
    /* A panel that opens over 4 s, looked at four times a second for 20 min. */
    float Open(double t) => (float)Math.Min(1, Math.Max(0, (t - 600.1) / 4));
    for (int i = 0; i <= 4 * 1200; i++) p.Observe(5, 1, StateChannel.Look, Open(i * 0.25), false, i * 0.25);
    double worst = 0;
    for (double t = 0; t < 1200; t += 0.05) { Look(t, out float v); worst = Math.Max(worst, Math.Abs(v - Open(t))); }
    Check(worst < 0.07 && p.Lines[PartStateHistory.KeyOf(5, 1, StateChannel.Look)].Count <= 7, $"a panel opening reads back as it moved ({worst:F3} off at most)");

    double a = double.NegativeInfinity, b = double.PositiveInfinity;
    p.TryRead(5, 1, StateChannel.Look, 300, out _, ref a, ref b);
    Check(a <= 0 && b > 599 && b < 601, $"while it is still, a read says how long for ({a:F1} to {b:F1})");
    a = double.NegativeInfinity;
    b = double.PositiveInfinity;
    p.TryRead(5, 1, StateChannel.Look, 1100, out _, ref a, ref b);
    int version = p.Version;
    p.Observe(5, 1, StateChannel.Look, 1, false, 1201);
    Check(double.IsPositiveInfinity(b) && p.Version == version, "a state that has not changed since leaves earlier reads standing");

    p.Observe(5, 1, StateChannel.Look, PartStateHistory.Broken, false, 1300);
    Look(1299.9, out float whole);
    Look(1300, out float broken);
    Check(whole == 1 && broken == PartStateHistory.Broken, "a panel torn off goes at once, not by degrees");

    p.Observe(6, 0, StateChannel.Look, 2, true, 1300);
    p.Observe(6, 0, StateChannel.Look, 4, true, 1400);
    a = double.NegativeInfinity;
    b = double.PositiveInfinity;
    p.TryRead(6, 0, StateChannel.Look, 1350, out float variant, ref a, ref b);
    p.TryRead(6, 0, StateChannel.Look, 1200, out float before, ref a, ref b);
    Check(variant == 2 && before == 2, "a variant holds until it changes, and before the first record is the first one");

    p.Rewind(602);
    Look(601.9, out float mid);
    Look(700, out float after);
    Check(Near(mid, 0.45, 0.07) && Near(after, 0.475, 0.07) && !p.Lines.ContainsKey(PartStateHistory.KeyOf(6, 0, StateChannel.Look)), "a rewind into a movement stops there");
}

/* ---- a panel following the Sun ---- */
{
    const double Never = double.NegativeInfinity;
    PanelTurn At(double target, double since, double ut)
    {
        var t = new PanelTurn();
        t.Open(target, since, 0.25, ut);
        return t;
    }
    Check(Near(At(120, Never, 50).Degrees, 120, 1e-9) && Near(At(-250, Never, 50).Degrees, 110, 1e-9), "a panel open before anything known faces the Sun");
    Check(Near(At(100, 50, 50).Degrees, 0, 1e-9) && Near(At(100, 50, 54).Degrees, 63.2, 0.1) && Near(At(100, 50, 90).Degrees, 100, 0.01), "one that has just opened turns to it by degrees");

    /* As the game steps it, at 50 frames a second. */
    var turn = new PanelTurn();
    double game = 0, worst = 0;
    for (int i = 0; i <= 50 * 40; i++)
    {
        double ut = 50 + i * 0.02, sun = ut < 70 ? 100 : 100 + (ut - 70) * 9;
        if (i > 0) game += Math.IEEERemainder(sun - game, 360) * 0.02 * 0.25;
        turn.Open(sun, 50, 0.25, ut);
        worst = Math.Max(worst, Math.Abs(Math.IEEERemainder(turn.Degrees - game, 360)));
    }
    Check(worst < 0.5, $"it lags a turning craft as the game's does, across half a turn too ({worst:F2} deg off at most)");

    double held = turn.Degrees;
    turn.Open(20, Never, 0.25, 90);
    Check(turn.Degrees == held, "a second drawing of the same instant turns it no further");
    turn.Open(20, Never, 0.25, 60);
    Check(Near(turn.Degrees, 20, 1e-9), "a jump to another instant does not swing it there");

    turn.Moving(0.9, 60.02);
    bool eased = turn.Degrees > 19 && turn.Degrees < 20;
    turn.Moving(0, 60.04);
    var opening = new PanelTurn();
    opening.Moving(0.5, 10);
    Check(eased && turn.Degrees == 0 && opening.Degrees == 0, "it is back at rest once shut, and at rest while it opens");

    /*
     * A panel already open when its craft loads, on a pivot that rests turned
     * (-0.5, -0.5, -0.5, 0.5) and stands at 146.8 degrees about y: its
     * rotation is recorded as the game has it, with no rest to measure from,
     * and read back the same. Then it turns on past half a turn, where the
     * recorded sign flips, without sweeping back the long way.
     */
    var states = new PartStateHistory();
    void Pivot(double ut, double degrees)
    {
        double h = degrees * Math.PI / 360;
        ClampLook.Recorded(0f, (float)Math.Sin(h), 0f, (float)Math.Cos(h), out float x, out float y, out float z);
        states.Observe(9, 1, StateChannel.PanelTurnX, x, true, ut);
        states.Observe(9, 1, StateChannel.PanelTurnY, y, false, ut);
        states.Observe(9, 1, StateChannel.PanelTurnZ, z, false, ut);
    }
    double ReadDegrees(double ut)
    {
        double a = double.NegativeInfinity, b = double.PositiveInfinity;
        states.TryRead(9, 1, StateChannel.PanelTurnX, ut, out float x, ref a, ref b);
        states.TryRead(9, 1, StateChannel.PanelTurnY, ut, out float y, ref a, ref b);
        states.TryRead(9, 1, StateChannel.PanelTurnZ, ut, out float z, ref a, ref b);
        ClampLook.TryTurn(ref x, ref y, ref z, out float w);
        return 2 * Math.Atan2(y, w) * 180 / Math.PI;
    }
    ClampLook.Recorded(-0.5f, -0.5f, -0.5f, 0.5f, out float rx, out float ry, out float rz);
    states.Observe(8, 1, StateChannel.PanelTurnX, rx, true, 50);
    states.Observe(8, 1, StateChannel.PanelTurnY, ry, true, 50);
    states.Observe(8, 1, StateChannel.PanelTurnZ, rz, true, 50);
    double ra = double.NegativeInfinity, rb = double.PositiveInfinity;
    states.TryRead(8, 1, StateChannel.PanelTurnY, 60, out float restY, ref ra, ref rb);
    Pivot(100, 146.8);
    Pivot(110, 178);
    Pivot(111, 182);
    double loaded = ReadDegrees(100), across = ReadDegrees(110.5), after = ReadDegrees(111);
    Check(Math.Abs(restY + 0.5) < 1e-6 && Near(loaded, 146.8, 0.2) && Math.Abs(across) > 175 && Near(Math.IEEERemainder(after - 182, 360), 0, 0.2)
        && !states.RecordedBy(9, 1, StateChannel.PanelTurnX, 99) && states.RecordedBy(9, 1, StateChannel.PanelTurnX, 100),
        $"a panel open at load is read back as the game turned it ({loaded:F1} deg), past half a turn without sweeping back ({across:F1}), from its first record on");
}

/* ---- a camera whose part has gone ---- */
{
    var h = new AimHistory();
    var cam = new object();
    for (int i = 0; i <= 100; i++) h.Observe(Cam, cam, 100 + i * 0.1, i, 5, 40);
    h.EndAt(Cam, 110.5);
    int corners = h.CornerCount;
    for (int i = 0; i < 100; i++) h.EndAt(Cam, 110.5);
    Check(h.CornerCount == corners && h.TryAimAt(Cam, 110.5, out var a) && a.Yaw == 100 && a.Pitch == 5 && !h.TryAimAt(Cam, 110.51, out _),
        "its aim is held to the end of its part, and saying so again adds nothing");
    Check(h.TryAimAt(Cam, 105, out a) && Near(a.Yaw, 50, 0.1), "the aim before that is unchanged");

    /* Closed first, as a save read back is. */
    var closed = new AimHistory();
    closed.Observe(Cam, cam, 100, 20, 0, 40);
    closed.Observe(Cam, cam, 110, 20, 0, 40);
    closed.End(Cam, cam);
    closed.EndAt(Cam, 110.5);
    Check(closed.TryAimAt(Cam, 110.5, out a) && a.Yaw == 20 && !closed.TryAimAt(Cam, 111, out _), "one already closed a moment short is held to the end as well");
    closed.EndAt(Cam, 105);
    Check(closed.TryAimAt(Cam, 110, out _), "an end before its last aim takes nothing away");
    closed.Observe(Cam, new object(), 200, 0, 0, 60);
    Check(!closed.TryAimAt(Cam, 150, out _) && closed.TryAimAt(Cam, 200, out _), "the part come back starts a new stretch");
    closed.EndAt(99, 5);
    Check(closed.CameraCount == 1, "a camera never recorded is not made up");

    /* Too many cameras: the kept one is the oldest, and stays. */
    var full = new AimHistory { Held = id => id == 1 };
    for (uint id = 1; id <= AimHistory.MaxCameras + 10; id++) full.Observe(id, cam, 100 + id, 0, 0, 60);
    Check(full.CameraCount == AimHistory.MaxCameras && full.TryAimAt(1, 101, out _) && !full.TryAimAt(2, 102, out _), "a camera still wanted keeps its aims when others make way");
    full.Held = _ => true;
    full.Observe(500, cam, 900, 0, 0, 60);
    Check(full.CameraCount == AimHistory.MaxCameras && !full.TryAimAt(1, 101, out _) && full.TryAimAt(500, 900, out _), "unless all of them are, when the oldest goes");
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
