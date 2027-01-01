using System;
using Kerbcast;
using Kerbcast.Api;

static partial class Program
{
    static int failures;

    static void Check(bool cond, string msg)
    {
        Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
        if (!cond) failures++;
    }

    static bool Near(double a, double b, double tol = 1e-9) => Math.Abs(a - b) <= tol;

    static CommandLock NewLock() => new CommandLock(new WorldModelStore(null, _ => { }), null);

    /* A camera as the plugin drives one: it holds nothing itself, asks for its step, and says when a frame went out. */
    sealed class Rig
    {
        public readonly CommandLock Lock = NewLock();
        public readonly CaptureEpoch Epoch = new CaptureEpoch();
        public readonly ShownTimes Times;
        public LockOptions Options;

        public Rig(LockOptions options = LockOptions.None, string owner = "modA")
        {
            Times = new ShownTimes(() => Epoch.Value);
            Options = options;
            Take(owner);
        }

        /* As KerbcastControl.TakeLockCore: only a take that starts a tenure clears. */
        public LockResult Take(string owner)
        {
            var r = Lock.Take(owner, Options, null, 0);
            if (r == LockResult.Taken) Times.Clear();
            return r;
        }

        public void Release(string owner)
        {
            if (Lock.Release(owner)) Times.Clear();
        }

        public ShownTimeResult Set(uint id, ShownTime s, string owner = "modA", ShownCamera camera = ShownCamera.Part, bool lightSpeed = true) =>
            Times.Set(Lock, id, camera, lightSpeed, s, owner, 0);

        public ShownFrame Capture(uint id, double now)
        {
            var f = Times.Next(id, now, (Lock.Options & LockOptions.WithholdUnordered) != 0);
            Times.Sent(id, f);
            return f;
        }
    }

    static ShownTime Clock(double at, double shown, double rate = 1, double notAfter = double.PositiveInfinity, bool restart = false) =>
        new ShownTime { AtUt = at, ShownUt = shown, Rate = rate, NotAfterUt = notAfter, Restart = restart };

    static bool Is(ShownFrame f, ShownStep step, double ut) => f.Step == step && Near(f.Ut, ut, 1e-6);

    static int Main()
    {
        ClockTests();
        HoldAndRestartTests();
        TryShownTests();
        AuthorityTests();
        RebuildTests();
        KeepTests();
        MountTests();
        RefusesPresentTests();
        JointRestTests();
        SwitchSourceTests();
        GroundTests();
        AirTests();
        GateSourceTests();
        TurnTests();
        AncestorTests();
        SkyTests();
        DayTests();
        KeptCameraTests();
        KeptSaveTests();
        PartEndTests();
        LocalTests();
        ScaledTests();
        HeldTests();
        ScaledSourceTests();
        LayerSourceTests();
        PastFailureTests();
        GlareSourceTests();
        GlareOverlapTests();
        CrewStillTests();
        Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    static void ClockTests()
    {
        Check(ShownTimes.At(Clock(1000, 900), 1010) == 910, "clock: a rate of 1 keeps its distance from the present");
        Check(ShownTimes.At(Clock(1000, 900, 2), 1010) == 920, "clock: a rate of 2 gains on it");
        Check(ShownTimes.At(Clock(1000, 900, 0), 5000) == 900, "clock: a rate of 0 holds one instant");
        Check(ShownTimes.At(Clock(1000, 900, 1, 905), 1010) == 905, "clock: it stops at NotAfterUt");
        Check(ShownTimes.At(Clock(1000, 900, 10), 1100) == 1100, "clock: and never passes the present");
        Check(ShownTimes.At(Clock(1000, 2000), 1000) == 1000, "clock: an instant in the future is the present");
        Check(ShownTimes.At(Clock(1000, 5, 1), 900) == 0, "clock: it never reads before the game's first moment");

        var r = new Rig();
        Check(Is(r.Capture(7, 1000), ShownStep.Present, 1000), "a camera told nothing shows the present");
        r = new Rig();
        r.Set(7, Clock(1000, 900));
        Check(Is(r.Capture(7, 1000), ShownStep.Draw, 900) && Is(r.Capture(7, 1001), ShownStep.Draw, 901), "a told camera draws its clock's instant, frame after frame");
        Check(Is(r.Capture(8, 1001), ShownStep.Present, 1001), "and no other camera's changes");
        r.Set(7, Clock(1001, 901, 11));
        Check(Is(r.Capture(7, 1006), ShownStep.Draw, 956) && Is(r.Capture(7, 1012), ShownStep.Present, 1012), "a clock that reaches the present shows it");
        r.Set(7, null);
        Check(Is(r.Capture(7, 1013), ShownStep.Present, 1013), "null shows the present");
        r = new Rig();
        r.Set(7, Clock(1000, 900, 0));
        Check(Is(r.Capture(7, 1000), ShownStep.Draw, 900) && Is(r.Capture(7, 1005), ShownStep.Draw, 900), "a held instant is still sent");
    }

    static void TryShownTests()
    {
        var rig = new Rig();
        Check(!rig.Times.TryShown(1, 1000, out _), "shown: a camera told nothing shows no recorded instant");
        rig.Set(1, Clock(1000, 900, restart: true));
        rig.Capture(1, 1050);
        uint before = rig.Capture(1, 1051).Restarts;
        Check(rig.Times.TryShown(1, 1010, out double ut) && Near(ut, 910), "shown: a clock's instant is given even where the camera would hold");
        Check(rig.Capture(1, 1052).Restarts == before, "shown: and asking changes nothing");
        rig.Set(1, Clock(1000, 1000));
        Check(!rig.Times.TryShown(1, 1010, out _), "shown: a clock at the present needs no record");
        rig.Set(1, null);
        Check(!rig.Times.TryShown(1, 1010, out _), "shown: nor does one told the present");
    }

    static void HoldAndRestartTests()
    {
        var r = new Rig();
        r.Set(7, Clock(1000, 900));
        r.Capture(7, 1010);
        r.Set(7, Clock(1010, 905));
        var held = r.Capture(7, 1010);
        Check(held.Step == ShownStep.Hold && r.Capture(7, 1014).Step == ShownStep.Hold, "without a restart a clock set back sends nothing");
        Check(Is(r.Capture(7, 1015), ShownStep.Draw, 910) && r.Capture(7, 1016).Restarts == 0, "until it passes the last instant drawn, and that is no restart");

        r.Set(7, Clock(1016, 800, restart: true));
        var again = r.Capture(7, 1016);
        Check(Is(again, ShownStep.Draw, 800) && again.Restarts == 1, "a restart goes back at once and counts");
        Check(r.Capture(7, 1017).Restarts == 1 && Is(r.Capture(7, 1018), ShownStep.Draw, 802), "it acts once: the frames after it carry the same count");
        r.Set(7, Clock(1018, 790));
        Check(r.Capture(7, 1018).Step == ShownStep.Hold, "and the next call without one holds again");
        r.Set(7, Clock(1018, 850, restart: true));
        Check(r.Capture(7, 1018).Restarts == 2, "a restart forwards counts too, once for its call");

        r = new Rig();
        r.Capture(7, 1000);
        r.Set(7, Clock(1000, 990));
        Check(r.Capture(7, 1000).Step == ShownStep.Hold && r.Capture(7, 1010).Step == ShownStep.Draw, "a picture of the present holds a clock back as well");

        r = new Rig();
        r.Set(7, Clock(1000, 900));
        var skipped = r.Times.Next(7, 1000, false);
        r.Set(7, Clock(1000, 890));
        Check(skipped.Step == ShownStep.Draw && r.Capture(7, 1000).Step == ShownStep.Draw, "an instant that was never sent holds nothing back");

        r = new Rig();
        r.Set(7, Clock(1000, 990));
        r.Capture(7, 1000);
        r.Epoch.Bump();
        r.Set(7, Clock(500, 400));
        Check(Is(r.Capture(7, 500), ShownStep.Draw, 400), "after game time jumps back, an instant drawn before the jump holds nothing back");
    }

    static void AuthorityTests()
    {
        var r = new Rig();
        Check(r.Set(7, Clock(1, 1), "modB") == ShownTimeResult.NotLockHolder && r.Set(7, null, null) == ShownTimeResult.NotLockHolder, "only the lock's holder sets a shown time");
        Check(new ShownTimes(() => 0).Set(NewLock(), 7, ShownCamera.Part, true, null, "modA", 0) == ShownTimeResult.NotLockHolder, "with nobody holding it nobody may");
        Check(r.Set(9, Clock(1, 1), camera: ShownCamera.None) == ShownTimeResult.UnknownCamera, "an id with no camera now is UnknownCamera");
        Check(r.Set(9, null, camera: ShownCamera.Other) == ShownTimeResult.NotSupported, "a camera that shows only the present is NotSupported");
        r.Set(7, Clock(1000, 900));
        Check(r.Set(7, Clock(double.NaN, 1)) == ShownTimeResult.BadNumber && r.Set(7, Clock(1, double.PositiveInfinity)) == ShownTimeResult.BadNumber
            && r.Set(7, Clock(1, 1, -0.5)) == ShownTimeResult.BadNumber && r.Set(7, Clock(1, 1, double.NaN)) == ShownTimeResult.BadNumber
            && r.Set(7, Clock(1, 1, 1, double.NaN, restart: true)) == ShownTimeResult.BadNumber
            && r.Set(7, Clock(1, 1, 1, double.NegativeInfinity)) == ShownTimeResult.BadNumber, "bad numbers are refused");
        var kept = r.Capture(7, 1000);
        Check(Is(kept, ShownStep.Draw, 900) && kept.Restarts == 0, "and change neither the clock nor the count");
        Check(r.Set(7, Clock(1000, 800, restart: true), lightSpeed: false) == ShownTimeResult.NoLightSpeed && Is(r.Capture(7, 1001), ShownStep.Draw, 901),
            "with no light speed a clock is refused and changes nothing, since no earlier instant could be drawn");
        Check(r.Set(9, Clock(1, 1), camera: ShownCamera.None, lightSpeed: false) == ShownTimeResult.UnknownCamera
            && r.Set(7, Clock(double.NaN, 1), lightSpeed: false) == ShownTimeResult.BadNumber, "an unknown camera or a bad number is said first");

        int calls = r.Lock.Calls;
        r.Set(7, null);
        r.Set(9, null, camera: ShownCamera.None);
        Check(r.Lock.Calls == calls + 2, "the holder's call is a heartbeat whatever its result");

        r.Set(7, Clock(1000, 900));
        Check(r.Lock.TimedOut(100) && Is(r.Capture(7, 1100), ShownStep.Draw, 1000), "a silent holder's clocks run on");
        r.Take("modA");
        Check(Is(r.Capture(7, 1101), ShownStep.Draw, 1001), "a renewed lock keeps them");
        r.Release("modA");
        Check(Is(r.Capture(7, 1102), ShownStep.Present, 1102), "a release returns the camera to the present");
        r.Take("modB");
        Check(Is(r.Capture(7, 1103), ShownStep.Present, 1103), "and the next holder starts with nothing told");
        r.Release("modB");
        r.Take("modA");
        r.Set(7, Clock(1104, 1000));
        var after = r.Capture(7, 1104);
        Check(Is(after, ShownStep.Draw, 1000) && after.Restarts != 0, "after a clear nothing holds the camera back, but going behind what viewers were sent counts as a restart");
        var next = r.Capture(7, 1105);
        Check(next.Restarts == after.Restarts, "once");

        r = new Rig(LockOptions.WithholdUnordered);
        Check(Is(r.Capture(7, 1000), ShownStep.Withhold, 1000), "WithholdUnordered: a camera told nothing is withheld, stamped with the present");
        r.Set(7, null);
        Check(r.Capture(7, 1001).Step == ShownStep.Present, "told to show the present, it does: null is not the same as never told");
        r = new Rig(LockOptions.WithholdUnordered);
        r.Capture(7, 1000);
        r.Set(7, Clock(1001, 900));
        var first = r.Capture(7, 1001);
        Check(Is(first, ShownStep.Draw, 900) && first.Restarts != 0, "withheld frames drew nothing, so the first clock is not held; its earlier stamp counts as a restart");
        r.Release("modA");
        Check(r.Capture(7, 1002).Step == ShownStep.Present, "the option goes with the lock");
        r = new Rig(LockOptions.WorldModelRequired);
        Check(r.Capture(7, 1000).Step == ShownStep.Present, "a holder that never asked for it sees no change");
    }

    /* The plugin disposes the old craft's cameras on a switch and builds new ones under the same ids on the way back. */
    static void RebuildTests()
    {
        /* A reserved scene is locked before its owner calls: withheld from the first frame, and the owner's first take is a renewal. */
        var reservation = new LockReservation();
        reservation.Reserve("modA", "ShownTime.Tests");
        reservation.NoteTake("modA", null, LockOptions.WithholdUnordered);
        var reserved = new Rig(reservation.StartOptions);
        Check(reserved.Capture(7, 1000).Step == ShownStep.Withhold, "reserved: no frame of the present goes out before the owner's first call");
        reserved.Options = LockOptions.WithholdUnordered;
        reserved.Set(7, Clock(1000, 900));
        Check(reserved.Take("modA") == LockResult.Renewed && Is(reserved.Capture(7, 1000), ShownStep.Draw, 900), "reserved: a renewal keeps the clocks");
        reserved.Release("modA");
        Check(reserved.Take("modB") == LockResult.Taken && reserved.Capture(7, 1001).Step == ShownStep.Withhold, "reserved: and a take clears them");

        var r = new Rig(LockOptions.WithholdUnordered);
        r.Set(7, Clock(1000, 900));
        r.Set(8, Clock(1000, 900, restart: true));
        r.Capture(7, 1000);
        r.Capture(8, 1000);
        /* Another craft is flown for 20 s: no camera wears either id, and nothing is captured. */
        Check(r.Set(7, Clock(1010, 910), camera: ShownCamera.None) == ShownTimeResult.UnknownCamera, "rebuild: a camera switched away is UnknownCamera");
        var seven = r.Capture(7, 1020);
        Check(Is(seven, ShownStep.Draw, 920) && seven.Restarts == 0, "rebuild: its first frame is its clock's instant, which ran on meanwhile, not the present and not a replay");
        var eight = r.Capture(8, 1020);
        Check(Is(eight, ShownStep.Draw, 920) && eight.Restarts == 1, "rebuild: the restart count is kept and the restart does not act again");
        r.Set(7, Clock(1020, 915));
        Check(r.Capture(7, 1020).Step == ShownStep.Hold, "rebuild: the last instant drawn still holds the rebuilt camera");
        Check(r.Capture(9, 1020).Step == ShownStep.Withhold, "rebuild: a camera never seen before and told nothing is withheld from its first frame");
        r.Set(9, Clock(1020, 700));
        Check(Is(r.Capture(9, 1020), ShownStep.Draw, 700), "rebuild: one told before its first drawn frame may show an instant from before it existed");

        /* A scene change makes a new authority, and with it a new table. */
        var scene = new Rig();
        Check(scene.Capture(7, 1021).Step == ShownStep.Present && scene.Capture(7, 1021).Restarts == 0, "a new scene starts with nothing told");
    }

    static void KeepTests()
    {
        double applied = -1;
        var keep = new HistoryKeep(s => applied = s);
        var lk = NewLock();
        Check(!keep.Keep(lk, 60, "modA", 0) && !keep.Keep(null, 60, "modA", 0) && !keep.Keep(lk, 0, "modA", 0) && applied == -1, "keep: refused without the lock");
        lk.Take("modA", LockOptions.None, null, 0);
        int calls = lk.Calls;
        Check(keep.Keep(lk, 60, "modA", 0) && applied == 60 && lk.Calls == calls + 1, "keep: the holder's is applied and is a heartbeat");
        Check(!keep.Keep(lk, double.NaN, "modA", 0) && !keep.Keep(lk, -1, "modA", 0) && !keep.Keep(lk, double.PositiveInfinity, "modA", 0) && applied == 60, "keep: a bad number changes nothing");
        Check(!keep.Keep(lk, 0, "modB", 0) && !keep.Keep(lk, 0, null, 0) && applied == 60, "keep: nobody else ends it");
        lk.Release("modA");
        Check(applied == 60, "keep: it outlives the lock");
        Check(keep.Keep(null, 0, "modA", 0) && applied == 0 && keep.Owner == null, "keep: its owner ends it with 0, lock or not");
        lk.Take("modA", LockOptions.None, null, 0);
        keep.Keep(lk, 60, "modA", 0);
        keep.LockTaken("modA");
        Check(applied == 60, "keep: its owner taking the lock again, as at the next scene, keeps it");
        keep.LockTaken("modB");
        Check(applied == 0, "keep: another owner taking the lock ends it");
        keep.Keep(lk, 60, "modA", 0);
        keep.End();
        Check(applied == 0, "keep: a different game loading ends it");

        var reservation = new LockReservation { Cleared = keep.ReservationCleared };
        const string me = "ShownTime.Tests";
        reservation.Reserve("modB", me);
        keep.Keep(lk, 60, "modA", 0);
        reservation.Clear("modB");
        Check(applied == 60, "keep: another owner's reservation going leaves it");
        reservation.Reserve("modA", me);
        reservation.Clear("modA");
        Check(applied == 0, "keep: its owner's reservation being cleared ends it");
        keep.Keep(lk, 60, "modA", 0);
        reservation.Reserve("modA", me);
        reservation.ClearForPlayer();
        Check(applied == 0, "keep: by the player too");
        keep.Keep(lk, 60, "modA", 0);
        reservation.Reserve("modA", me);
        reservation.LapseUnless(_ => false);
        Check(applied == 0, "keep: or by its assembly being gone");

        int accepted = 0;
        var heard = new HistoryKeep(_ => { }, () => accepted++);
        var held = NewLock();
        heard.Keep(held, 60, "modA", 0);
        held.Take("modA", LockOptions.None, null, 0);
        heard.Keep(held, 0, "modA", 0);
        heard.Keep(held, 0, "modA", 0);
        heard.Keep(held, double.NaN, "modA", 0);
        Check(accepted == 2, "keep: every accepted call is heard, one asking for none or for no change too, and a refused one is not");

        var h = new LightHistory { SystemDiameterM = 2.4e11 };
        double light = h.HorizonS;
        Check(!h.Active, "history: off with nobody asking");
        h.SetKeep(500);
        Check(h.Active && Near(h.HorizonS, light + 500, 1e-6) && Near(h.LightHorizonS, light, 1e-6), "history: a keep turns it on and lengthens its horizon, not the light's own");
        h.SetKeep(0);
        Check(!h.Active && Near(h.HorizonS, light, 1e-6), "history: and it ends with it");

        /* One history and one keep for the process; a lock per scene. The holder's light speed goes with every release and scene end. */
        var ring = new LightHistory { SystemDiameterM = 2.4e11 };
        ring.SetBodies(new[] { new HistoryBody { Index = 0, Mu = 3.5e12, SoiRadius = 8.4e7, Radius = 6e5 } });
        var kept = new HistoryKeep(ring.SetKeep);
        bool Recorded() => ring.TryStateAt(42u, 100, out _);
        void LoseSpeed() => ring.SetLightSpeed(null);
        var one = NewLock();
        one.Take("modA", LockOptions.None, null, 0);
        kept.LockTaken("modA");
        ring.SetLightSpeed(299792458.0);
        kept.Keep(one, 600, "modA", 0);
        ring.Sample(LightHistory.CraftKey(42), new HistoryState { Ut = 100, Body = 0, Position = new DVec3(7e5, 0, 0), Velocity = new DVec3(0, 2200, 0), Attitude = DQuat.Identity }, false, false);
        Check(Recorded(), "record: a craft is recorded");
        one.Release("modA");
        LoseSpeed();
        Check(ring.Active && Recorded(), "record: it survives the lock's release while kept");
        one.Take("modA", LockOptions.None, null, 0);
        kept.LockTaken("modA");
        ring.SetLightSpeed(299792458.0);
        Check(Recorded(), "record: and the lock being taken again");
        one.Clear();
        LoseSpeed();
        Check(ring.Active && Recorded(), "record: and the scene ending");
        var two = NewLock();
        two.Take("modA", LockOptions.None, null, 0);
        kept.LockTaken("modA");
        ring.SetLightSpeed(299792458.0);
        Check(Recorded(), "record: and the next scene's lock");
        two.Clear();
        LoseSpeed();
        kept.Keep(null, 0, "modA", 0);
        Check(!ring.Active && !Recorded(), "record: with nothing else holding it, it goes when the keep ends");
    }
}
