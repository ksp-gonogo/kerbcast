using System;
using System.Collections.Generic;
using System.Linq;
using Kerbcast;
using Kerbcast.Api;

/* A camera whose part is gone, from the loss to the picture its viewers get, scene by scene. */
static partial class Program
{
    /* One scene as KerbcastCore runs it: the cameras kept, the clocks, and the time. */
    sealed class KeptScene
    {
        public readonly KeptCameras Kept;
        public readonly ShownTimes Times = new ShownTimes(() => 0);
        public readonly CommandLock Lock = NewLock();
        public readonly HashSet<uint> Watched = new HashSet<uint>();

        public KeptScene(double keptSeconds)
        {
            KeptCameraStore.SceneStarted();
            Kept = new KeptCameras(Watched.Contains, Times.HasClock) { KeptSeconds = keptSeconds };
            foreach (var r in KeptCameraStore.All()) Kept.Adopt(r);
        }

        public bool Lose(uint id, double ut, bool wreck = false) =>
            Kept.TryKeep(new KeptCameraRecord { FlightId = id, Mount = new KeptMountData { CraftPersistentId = 7 }, PartEndUt = ut, PartSurvived = wreck }, out _);

        public void Take(bool withhold)
        {
            Lock.Take("m", withhold ? LockOptions.WithholdUnordered : LockOptions.None, null, 0f);
            Times.Clear();
        }

        public ShownTimeResult Show(uint id, ShownTime shown) => Times.Set(Lock, id, ShownCamera.Part, true, shown, "m", 0f);

        /* One capture at `now`: what goes out, or null for no frame. */
        public (KeptPicture Picture, double Ut, uint Restarts)? Capture(uint id, double now)
        {
            var shown = Times.Next(id, now, (Lock.Options & LockOptions.WithholdUnordered) != 0);
            if (shown.Step == ShownStep.Hold) return null;
            var picture = KeptFrames.Of(ref shown, Kept.PartEndUt(id));
            Times.Sent(id, shown);
            return (picture, shown.Ut, shown.Restarts);
        }

        public List<uint> Expire(double now)
        {
            var gone = new List<uint>();
            Kept.Expire(now, gone);
            return gone;
        }
    }

    /* A part as the game takes it apart: announced, dying with what hangs on it, dead. */
    static bool Die(PartLosses<string> losses, string part, bool explodes, bool water = false, params string[] along)
    {
        if (explodes) losses.Explosion();
        bool destroyed = losses.WillDie(part, water);
        foreach (var p in along)
        {
            destroyed &= losses.WillDie(p, false);
            losses.Died(p);
        }
        losses.Died(part);
        return destroyed;
    }

    /* Why a part ended, from the game's own calls to what the camera says, across scenes. */
    static void PartEndTests()
    {
        var losses = new PartLosses<string>();
        Check(Die(losses, "tank", true, false, "camera", "strut"), "end: an explosion destroys the part and the small ones on it");
        Check(!Die(losses, "clamp", false), "end: a part removed right after is not taken for destroyed");
        Check(Die(losses, "nose", false, water: true, "camera") && !Die(losses, "clamp", false), "end: a part broken by hitting water is destroyed, with no explosion");
        losses.Explosion();
        losses.WillDie("tank", false);
        losses.Explosion();
        losses.WillDie("camera", false);
        losses.Died("camera");
        losses.Died("tank");
        Check(!losses.WillDie("clamp", false), "end: an explosion set off inside another marks nothing after it");
        losses.Explosion();
        losses.WillDie("tank", false);
        losses.Settle();
        Check(!losses.WillDie("clamp", false), "end: nor does one the game never finished, a frame on");

        KeptCameraStore.Clear();
        var s = new KeptScene(3600);
        bool Lose(uint id, double at, double found, bool wreck = false) => s.Kept.TryKeep(new KeptCameraRecord
        {
            FlightId = id, Mount = new KeptMountData { CraftPersistentId = 7 }, PartEndUt = s.Kept.EndUt(id, found),
            PartSurvived = wreck, PartDestroyed = s.Kept.WasDestroyed(id, found),
        }, out _) && s.Kept.PartEndUt(id) == at;
        s.Kept.PartWillDie(1, 1000, destroyed: true);
        Check(Lose(1, 1000, 1000.02) && s.Kept.PartDestroyed(1), "end: a part seen destroyed says so");
        Check(Lose(2, 1010, 1010) && !s.Kept.PartDestroyed(2), "end: one unloaded, or whose whole craft was recovered, terminated or lost on rails, dies with no word and is not");
        s.Kept.PartWillDie(3, 1020, destroyed: false);
        Check(Lose(3, 1020, 1020.02) && !s.Kept.PartDestroyed(3), "end: nor is one the game put away");
        Check(Lose(4, 1030, 1030, wreck: true) && !s.Kept.PartDestroyed(4), "end: nor one left standing on a wreck");
        Check(!s.Kept.PartDestroyed(99), "end: nor a live one");

        KeptCameraStore.SceneEnding();
        var next = new KeptScene(3600);
        Check(next.Kept.PartDestroyed(1) && next.Kept.PartEndUt(1) == 1000 && !next.Kept.PartDestroyed(2) && next.Kept.PartEndUt(2) == 1010, "end: the next scene says the same");
        Check(next.Kept.GivesWayTo(1, false), "end: a live part takes its id back");
        next.Kept.Drop(1);
        Check(!next.Kept.PartDestroyed(1) && double.IsNaN(next.Kept.PartEndUt(1)) && !KeptCameraStore.TryGet(1, out _), "end: and nothing of the end is left");
        next.Kept.PartWillDie(5, 900, destroyed: true);
        Check(!next.Kept.WasDestroyed(5, 800), "end: a loss the game went back before did not happen");
        KeptCameraStore.Clear();

        Check(PartEndStatus.Json(double.NaN, false) == "", "end: the status of a live part has neither field");
        Check(PartEndStatus.Json(1234.5, true) == "      \"partEndUt\": 1234.5,\n      \"partDestroyed\": true,\n" && PartEndStatus.Json(7, false).Contains("\"partDestroyed\": false"), "end: a kept one's has both");
    }

    static ShownTime Late(double by, double now) => new ShownTime { AtUt = now, ShownUt = now - by, Rate = 1, NotAfterUt = double.PositiveInfinity };

    static readonly PartLife Alive = new PartLife { MountAlive = true };
    static readonly PartLife DeadFlown = new PartLife { MountAlive = true, PartDead = true, CraftDead = true };

    static void KeptCameraTests()
    {
        /* Lost at 1000 and first watched ten minutes later, by a viewer shown everything 900 s late. */
        KeptCameraStore.Clear();
        var s = new KeptScene(3600);
        s.Take(withhold: false);
        s.Kept.PartWillDie(1, 1000, true);
        Check(s.Kept.IsGone(1, DeadFlown) && s.Kept.EndUt(1, 1000.02) == 1000 && s.Lose(1, 1000), "kept: the flown craft's root camera, which KSP never says was destroyed, is kept");
        Check(s.Capture(1, 1600)?.Picture == KeptPicture.PartAbsent && s.Capture(1, 1601)?.Picture == KeptPicture.PartAbsent, "kept: opened with no instant given it is black, its part absent");
        Check(s.Show(1, Late(900, 1602)) == ShownTimeResult.Ok, "kept: it takes a time like any part camera");
        var first = s.Capture(1, 1602);
        Check(first?.Picture == KeptPicture.Draw && first.Value.Ut == 702 && first.Value.Restarts > 0,
            "kept: the first instant given is drawn at once, though black went out stamped later, and viewers are told of the new run");
        Check(s.Capture(1, 1900) is { } last && last.Picture == KeptPicture.Draw && last.Ut == 1000, "kept: the descent plays to the part's last instant");
        Check(s.Capture(1, 1900.1) is { } after && after.Picture == KeptPicture.PartAbsent && Math.Abs(after.Ut - 1000.1) < 1e-6, "kept: and is black after it");
        Check(s.Show(1, Late(1200, 2000)) == ShownTimeResult.Ok && s.Capture(1, 2000) == null, "kept: going back over what was shown still waits for a restart");

        /* The game moves the player off the lost craft; its wreck still stands. A healthy craft left behind is another matter. */
        Check(s.Kept.KeepOnSwitch(1, DeadFlown, false, false), "kept: the automatic switch after a crash leaves the kept camera be");
        Check(s.Kept.KeepOnSwitch(2, Alive, onNewCraft: false, lostCraftWreck: true) && s.Lose(2, 1001, wreck: true) && !s.Kept.GivesWayTo(2, false) && s.Kept.GivesWayTo(2, true),
            "kept: a camera on the wreck stays too, until the player flies the wreck");
        Check(!s.Kept.KeepOnSwitch(3, Alive, false, lostCraftWreck: false), "kept: a switch from a healthy craft ends its cameras as ever");

        /* To the Space Center, the scene load asked for in the frame of another crash: the core takes in what is dead before it closes the store. */
        Check(s.Kept.IsGone(4, DeadFlown) && s.Lose(4, 2000), "kept: a part lost in the frame a scene load is asked for is kept");
        KeptCameraStore.SceneEnding();
        Check(!s.Lose(5, 2000), "kept: the parts the unloading scene destroys are not");

        var ksc = new KeptScene(3600);
        Check(ksc.Kept.Count == 3 && ksc.Kept.PartEndUt(1) == 1000, "kept: the next scene has them all");
        Check(ksc.Capture(1, 2001)?.Picture == KeptPicture.PartAbsent, "kept: before the lock is taken again its part is absent");
        ksc.Take(withhold: true);
        Check(ksc.Capture(1, 2001.1)?.Picture == KeptPicture.Withheld, "kept: taken again with withholding on it is withheld until ordered");
        ksc.Show(1, Late(1100, 2002));
        Check(ksc.Capture(1, 2002) is { } again && again.Picture == KeptPicture.Draw && again.Ut == 902, "kept: and then draws, black frames before it holding nothing back");
        ksc.Show(1, null);
        Check(ksc.Capture(1, 2003)?.Picture == KeptPicture.PartAbsent, "kept: told to show the present, its part is absent");

        /* A revert or a quickload to 1500: cameras of parts lost later go, and the live part takes its id. */
        KeptCameraStore.TimeWentBack(1500);
        Check(ksc.Expire(1500).SequenceEqual(new uint[] { 4 }) && ksc.Kept.IsKept(1), "kept: a quickload to before a loss drops that camera, and only that one");
        KeptCameraStore.SceneEnding();
        KeptCameraStore.TimeWentBack(500);
        Check(new KeptScene(3600).Kept.Count == 0, "kept: a revert to before every loss leaves none to bring back");

        /* Without history kept nothing of this happens. */
        var off = new KeptScene(0);
        off.Kept.PartWillDie(1, 1000, true);
        Check(!off.Kept.IsGone(1, DeadFlown) && off.Kept.IsGone(1, default) && !off.Kept.KeepOnSwitch(1, DeadFlown, false, true) && !off.Lose(1, 1000)
            && off.Expire(1000).Count == 0 && KeptCameraStore.Count == 0, "kept: with no history kept a camera ends with its objects, and only then");
    }
}
