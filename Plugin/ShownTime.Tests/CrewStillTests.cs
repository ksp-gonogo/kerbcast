using System;
using System.Collections.Generic;
using System.Linq;
using Kerbcast;
using Kerbcast.Api;

/* A kerbal camera told to show an earlier instant: which still it shows, and why it shows none. */
static partial class Program
{
    sealed class Image
    {
        public string Name;
        public bool Released;
        public override string ToString() => Name;
    }

    static void CrewStillTests()
    {
        var r = new Rig();
        Check(r.Set(8, Clock(1000, 900), camera: ShownCamera.Kerbal) == ShownTimeResult.Ok && Is(r.Capture(8, 1000), ShownStep.Draw, 900),
            "a kerbal camera takes a clock and draws its instant");
        var w = new Rig(LockOptions.WithholdUnordered);
        Check(w.Capture(8, 1000).Step == ShownStep.Withhold, "a kerbal camera told nothing under WithholdUnordered sends black");
        Check(w.Set(8, null, camera: ShownCamera.Kerbal) == ShownTimeResult.Ok && w.Capture(8, 1000).Step == ShownStep.Present,
            "told to show the present, it shows its kerbal live");

        var released = new List<Image>();
        var shelf = new StillShelf<Image>(i => { i.Released = true; released.Add(i); });
        Image Put(string kerbal, string look, double ut)
        {
            var i = new Image { Name = $"{kerbal}@{ut}" };
            shelf.Put(kerbal, look, ut, i);
            return i;
        }
        Check(shelf.Pick("Jeb", 100) == null && shelf.Wants("Jeb", "suit"), "with no still of a kerbal there is none to show, and one is wanted");
        var first = Put("Jeb", "suit", 100);
        Check(!shelf.Wants("Jeb", "suit") && shelf.Wants("Jeb", "helmet"), "a still is taken again only when the kerbal's look changes");
        var second = Put("Jeb", "helmet", 300);
        Check(shelf.Pick("Jeb", 200) == first && shelf.Pick("Jeb", 300) == second && shelf.Pick("Jeb", 900) == second,
            "an instant shows the latest still taken at or before it");
        Check(shelf.Pick("Jeb", 50) == null && shelf.Pick("Jeb", 100) == first, "an instant before every still shows none");
        Check(!first.Released, "a retake never replaces the still for earlier instants");
        Put("Jeb", "suit", 500);
        Put("Jeb", "helmet", 700);
        Check(shelf.CountOf("Jeb") == StillShelf<Image>.PerKerbal && !first.Released && second.Released,
            $"a kerbal keeps at most {StillShelf<Image>.PerKerbal}: a middle one goes, never the earliest");
        Check(shelf.Pick("Jeb", 50) == null && shelf.Pick("Jeb", 400) == first,
            "so an instant falls back to an older still, never to a newer one");
        shelf.Trim(600);
        Check(shelf.CountOf("Jeb") == 2 && shelf.Pick("Jeb", 600).Name == "Jeb@500", "a trim keeps the still in force at the floor and those after");
        shelf.Rewind(550);
        Check(shelf.CountOf("Jeb") == 1 && shelf.Pick("Jeb", 900).Name == "Jeb@500", "a rewind drops stills taken after it");

        Put("Ann", "suit", 10);
        Put("Ann", "helmet", 20);
        Put("Ann", "suit", 30);
        Put("Bob", "suit", 400);
        var bobLater = Put("Bob", "helmet", 2000);
        int filled = StillShelf<Image>.Total - shelf.Count;
        for (int k = 0; k < filled; k++) Put("Kerbal" + k, "suit", 1000 + k);
        Check(shelf.Count == StillShelf<Image>.Total, $"the shelf fills to {StillShelf<Image>.Total}");
        Put("Kerbal" + filled, "suit", 3000);
        Check(shelf.Count == StillShelf<Image>.Total && shelf.CountOf("Ann") == 2 && shelf.Pick("Ann", 25).Name == "Ann@10",
            "past the cap a middle still goes first, its instants falling back to an older one");
        Put("Kerbal" + (filled + 1), "suit", 3001);
        Put("Kerbal" + (filled + 2), "suit", 3002);
        Check(shelf.CountOf("Ann") == 1 && shelf.CountOf("Bob") == 1 && bobLater.Released && shelf.Pick("Bob", 2500).Name == "Bob@400",
            "then the latest of a kerbal with two, oldest first, never its earliest");
        int before = released.Count;
        var refused = new Image { Name = "late" };
        Check(!shelf.Put("Kerbal" + (filled + 3), "suit", 3003, refused) && refused.Released && released.Count == before + 1
            && shelf.Pick("Kerbal" + (filled + 3), 3003) == null && shelf.Count == StillShelf<Image>.Total,
            "with every still its kerbal's only one, a newly seen kerbal's is refused and it stays without one");
        Check(!shelf.Put("Jeb", "helmet", 3004, new Image { Name = "Jeb later" }) && shelf.CountOf("Jeb") == 1 && shelf.Pick("Jeb", 3005).Name == "Jeb@500",
            "and a retake is refused rather than take anyone's only still");
        Check(shelf.CountOf("Kerbal0") == 1 && shelf.CountOf("Ann") == 1, "nobody else's still changed");
        shelf.Clear();
        Check(shelf.Count == 0 && released.Count >= StillShelf<Image>.Total + 6, "another game lets every still go");

        Check(CrewStillRules.Reason(true, SeatAnswer.Seated, true) == UndrawnReason.None, "seated at the instant with a still: the still");
        Check(CrewStillRules.Reason(true, SeatAnswer.Seated, false) == UndrawnReason.NoStill, "seated with no still taken: NoStill");
        Check(CrewStillRules.Reason(true, SeatAnswer.NotSeated, true) == UndrawnReason.NotSeated, "in no seat at the instant: NotSeated, still or not");
        Check(CrewStillRules.Reason(true, SeatAnswer.NoRecord, true) == UndrawnReason.NoRecord, "a record that does not reach the instant: NoRecord");
        Check(CrewStillRules.Reason(false, SeatAnswer.Seated, true) == UndrawnReason.NoLightSpeed, "no light speed: nothing earlier is drawn");

        /* The reasons as the ring gives them, through what becomes of a kerbal after the instant. */
        var h = NewHistory();
        List<SeatRecord> Crew(params string[] kerbals) => kerbals.Select((k, i) => new SeatRecord { Kerbal = k, Part = 10, Seat = (byte)i }).ToList();
        Fly(h, 1, 100, 0);
        h.ObserveCrew(1, 100, Crew("Jeb", "Bill"));
        Fly(h, 2, 200, 50);
        h.ObserveCrew(2, 200, Crew());
        h.ObserveCrew(1, 200, Crew("Bill"));
        Fly(h, 3, 250, 90);
        h.ObserveCrew(3, 250, Crew());
        h.ObserveCrew(1, 260, Crew("Bill", "Val"));
        h.Destroyed(1, 300, h.Generation);
        UndrawnReason At(string kerbal, double ut, bool still = true) => CrewStillRules.Reason(true, h.SeatAt(kerbal, ut, out _), still);
        Check(At("Bill", 290) == UndrawnReason.None, "a kerbal who died after the instant still shows");
        Check(At("Jeb", 150) == UndrawnReason.None && At("Jeb", 210) == UndrawnReason.NotSeated, "one who went out after the instant shows, and not after going out");
        Check(At("Val", 255) == UndrawnReason.NotSeated && At("Val", 270) == UndrawnReason.None, "one who boards after the instant is NotSeated until the boarding");
        Check(At("Jeb", 50) == UndrawnReason.NoRecord, "before the record there is no answer");
        Check(At("Val", 270, still: false) == UndrawnReason.NoStill, "seated with no still taken of it: NoStill");

        /* Kept kerbal cameras through the store and a save. */
        KeptCameraStore.Clear();
        KeptCameraStore.SceneStarted();
        var crew = new KeptCameraRecord { FlightId = 12345, Kerbal = "Jebediah Kerman", KerbalPersistentId = 4242, CameraName = "Jeb", VesselName = "Ship \"1\"", CrewLocation = "eva", PartEndUt = 250 };
        Check(KeptCameraStore.Put(crew) && KeptCameraStore.TryGet(12345, out _), "a kerbal camera is kept with no part to describe");
        Check(!KeptCameraStore.Put(new KeptCameraRecord { FlightId = 1, PartEndUt = 10 }), "a record with neither a part nor a kerbal is not");
        var back = KeptCameraSave.ReadCrew(KeptCameraSave.WriteCrew(crew), out string err);
        Check(back != null && err == null && back.FlightId == 12345 && back.Kerbal == "Jebediah Kerman" && back.KerbalPersistentId == 4242 && back.CameraName == "Jeb"
            && back.VesselName == "Ship \"1\"" && back.CrewLocation == "eva" && back.PartEndUt == 250 && back.Mount == null, "a kept kerbal camera's record reads back");
        var bytes = KeptCameraSave.WriteCrew(crew);
        Check(KeptCameraSave.ReadCrew(bytes.Take(bytes.Length - 1).ToArray(), out err) == null && err != null
            && KeptCameraSave.Read(bytes, out _) == null, "a torn record is refused, and a part camera's reader refuses a kerbal's");
        KeptCameraStore.Restore("game", new[] { crew, new KeptCameraRecord { FlightId = 2, Kerbal = "", PartEndUt = 1 } });
        Check(KeptCameraStore.Count == 1 && KeptCameraStore.TryGet(12345, out _), "a save's kept kerbal camera is taken in, one with no kerbal is not");
        KeptCameraStore.TimeWentBack(200);
        Check(KeptCameraStore.Count == 0, "time going back before its kerbal was lost drops it");

        /* Kerbal cameras and part cameras keep their own places. */
        KeptCameraStore.Clear();
        var scene = new KeptScene(600);
        bool LoseKerbal(uint id, double ut) =>
            scene.Kept.TryKeep(new KeptCameraRecord { FlightId = id, Kerbal = "Kerbal" + id, PartEndUt = ut }, out _);
        for (uint i = 0; i < KeptCameras.MaxKept; i++) scene.Lose(100 + i, 10 + i);
        for (uint i = 0; i < KeptCameras.MaxKept; i++) LoseKerbal(200 + i, 10 + i);
        Check(scene.Kept.Count == 2 * KeptCameras.MaxKept, $"{KeptCameras.MaxKept} part cameras and {KeptCameras.MaxKept} kerbal cameras are kept side by side");
        Check(LoseKerbal(300, 50) && !scene.Kept.IsKept(200) && Enumerable.Range(100, KeptCameras.MaxKept).All(i => scene.Kept.IsKept((uint)i)),
            "another kerbal camera makes room among kerbal cameras, the first ended, never a part camera");
        Check(scene.Lose(400, 50) && !scene.Kept.IsKept(100) && scene.Kept.IsKept(300) && scene.Kept.IsKept(201),
            "and another part camera among part cameras, as before");
        for (uint i = 0; i < KeptCameras.MaxKept; i++) scene.Watched.Add(201 + i);
        scene.Watched.Add(300);
        Check(!LoseKerbal(301, 60) && scene.Kept.IsKept(101), "with every kept kerbal camera watched a new one is not kept, and no part camera goes for it");
        KeptCameraStore.Restore("game", Enumerable.Range(0, 20).Select(i => new KeptCameraRecord { FlightId = (uint)(500 + i), Kerbal = "K" + i, PartEndUt = i })
            .Concat(Enumerable.Range(0, 20).Select(i => KeptOn((uint)(600 + i), 7, (uint)(700 + i), i))));
        Check(KeptCameraStore.Count == 2 * KeptCameras.MaxKept, "a save brings back at most the cap of each kind");
        KeptCameraStore.Clear();
    }
}
