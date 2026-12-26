using System;
using System.Collections.Generic;
using System.Linq;
using Kerbcast;
using Kerbcast.Api;

/* Kept cameras through a save, a restart and a load, with the history they look into. */
static partial class Program
{
    static KeptCameraRecord KeptOn(uint id, uint craft, uint part, double endUt) => new KeptCameraRecord
    {
        FlightId = id, PartEndUt = endUt, PartDestroyed = true,
        Mount = new KeptMountData
        {
            PartPersistentId = part, CraftPersistentId = craft, PartName = "hc.aerocam", CameraTransformName = "",
            Chain = MountChain.From(new[] { new ChainNode { Parent = -1, Rotation = DQuat.Identity, Scale = new DVec3(1, 1, 1) } }, new KeyValuePair<string, int>[0]),
        },
    };

    /* What the save carries: the history, and each kept camera as the text of its record. */
    static (byte[] History, List<string> Kept) SaveWithKept(LightHistory h, double ut, IEnumerable<KeptCameraRecord> kept) =>
        (h.Save(ut, 1 << 20, out _), kept.Select(r => LightHistory.ToSaveText(KeptCameraSave.Write(r))).ToList());

    /* A new process loading that save: what LightHistoryHost.LoadFrom does with it. */
    static LightHistory LoadWithKept((byte[] History, List<string> Kept) save, double loadUt, string game, out int unreached)
    {
        KeptCameraStore.Clear();
        var ring = NewHistory();
        ring.Load(save.History, loadUt, out _);
        unreached = 0;
        var records = new List<KeptCameraRecord>();
        foreach (var text in save.Kept)
        {
            var r = KeptCameraSave.Read(LightHistory.FromSaveText(text), out _);
            if (r.PartEndUt > loadUt || !PastLens.Reaches(ring, r.Mount.CraftPersistentId, r.Mount.PartPersistentId, r.PartEndUt)) unreached++;
            else records.Add(r);
        }
        KeptCameraStore.Restore(game, records);
        return ring;
    }

    /* What a save written now carries: the store, as LightHistoryHost.SaveKept writes it. */
    static List<uint> SavedIds() => KeptCameraStore.All().Select(r => r.FlightId).ToList();

    /* A scene as KerbcastCore starts one: its kept cameras with the length and hold read when asked, never when the scene began. */
    static KeptCameras SceneOf(Func<double> keptSeconds, Func<bool> held)
    {
        KeptCameraStore.SceneStarted();
        var k = new KeptCameras(_ => false, _ => false);
        k.KeptSeconds = keptSeconds();
        k.Held = held();
        return k;
    }

    static List<uint> BroughtBack(KeptCameras k, double now, Func<double> keptSeconds, Func<bool> held, params uint[] live)
    {
        k.KeptSeconds = keptSeconds();
        k.Held = held();
        var ids = new List<uint>();
        foreach (var r in k.BringBack(now, live))
        {
            k.Adopt(r);
            ids.Add(r.FlightId);
        }
        ids.Sort();
        return ids;
    }

    /* The orders a load can come in, from a fresh start or within a session. */
    static void LoadOrderTests(LightHistory h, (byte[] History, List<string> Kept) save)
    {
        double keepS = 0;
        LightHistory ring = null;
        Func<double> seconds = () => keepS;
        Func<bool> held = () => ring != null && ring.HoldingRestored;

        /* Straight into flight: the scene starts, then the save is read, then the first rebuild brings cameras back. */
        KeptCameraStore.Clear();
        ring = null;
        var k = SceneOf(seconds, held);
        ring = LoadWithKept(save, 400, "save/1", out _);
        Check(SavedIds().Count == 2, "load order: a save written before the cameras are brought back still carries them");
        Check(BroughtBack(k, 400.5, seconds, held).SequenceEqual(new uint[] { 1001, 1002 }) && SavedIds().Count == 2,
            "load order: straight into flight, the scene began before the load and still brings them back, by the hold as it is now");

        /* What the Deck saw: a scene that took the hold from before the load lets them go for good. */
        KeptCameraStore.Clear();
        ring = LoadWithKept(save, 400, "save/1", out _);
        var stale = new KeptCameras(_ => false, _ => false) { KeptSeconds = 0, Held = false };
        stale.BringBack(400.5, null);
        Check(KeptCameraStore.Count == 0, "load order: a scene that read the hold before the load lets every camera go, which is why the core reads it when asked");

        /* The scene's first rebuild comes before the save is read: the store is taken in after, and the scene looks again. */
        KeptCameraStore.Clear();
        ring = null;
        k = SceneOf(seconds, held);
        Check(BroughtBack(k, 400, seconds, held).Count == 0 && !k.BringBackDue, "load order: a rebuild before the load has nothing to bring back");
        ring = LoadWithKept(save, 400, "save/1", out _);
        Check(k.RestoredSinceBringBack && k.BringBackDue, "load order: the load is noticed");
        Check(BroughtBack(k, 401, seconds, held).SequenceEqual(new uint[] { 1001, 1002 }) && !k.RestoredSinceBringBack,
            "load order: and the cameras come back in the same scene");
        Check(BroughtBack(k, 402, seconds, held).Count == 0 && k.Count == 2, "load order: once, not again on the next rebuild");

        /* From the Space Center into flight: the save was read before either scene. */
        KeptCameraStore.Clear();
        ring = LoadWithKept(save, 400, "save/1", out _);
        KeptCameraStore.SceneEnding();
        k = SceneOf(seconds, held);
        Check(BroughtBack(k, 410, seconds, held).SequenceEqual(new uint[] { 1001, 1002 }), "load order: through the Space Center they come back as before");

        /* F9 within the session, history kept: the quicksave's cameras replace those held, a camera lost since goes. */
        keepS = 3600;
        ring.ReleaseRestored();
        var quick = SaveWithKept(h, 400, new[] { KeptOn(1002, 1, 10, 299.5) });
        KeptCameraStore.SceneEnding();
        k = SceneOf(seconds, held);
        ring = LoadWithKept(quick, 400, "save/1", out _);
        Check(BroughtBack(k, 400.2, seconds, held).SequenceEqual(new uint[] { 1002 }) && SavedIds().SequenceEqual(new uint[] { 1002 }),
            "load order: a quickload brings back the quicksave's cameras and no others");

        /* Revert to launch: the launch's save has none of the cameras lost after it. */
        KeptCameraStore.Restore("save/1", new[] { KeptOn(1001, 1, 10, 300) });
        KeptCameraStore.SceneEnding();
        k = SceneOf(seconds, held);
        KeptCameraStore.TimeWentBack(150);
        var launch = SaveWithKept(h, 150, new KeptCameraRecord[0]);
        ring = LoadWithKept(launch, 150, "save/1", out _);
        Check(BroughtBack(k, 150, seconds, held).Count == 0 && KeptCameraStore.Count == 0, "load order: a revert to before the loss brings none back");

        /* A live part with a kept camera's id: the live one wins, before and after a load. */
        KeptCameraStore.Clear();
        ring = LoadWithKept(save, 400, "save/1", out _);
        k = SceneOf(seconds, held);
        Check(BroughtBack(k, 400, seconds, held, 1001).SequenceEqual(new uint[] { 1002 }) && !KeptCameraStore.TryGet(1001, out _),
            "load order: a live camera with the same id wins");
        keepS = 0;
        KeptCameraStore.Clear();
    }

    static void KeptSaveTests()
    {
        /* Lander 1 carries the camera's part 10 and is destroyed at 300; lander 2 flies on. */
        var h = NewHistory();
        for (double ut = 100; ut <= 300; ut += 50) Fly(h, 1, ut, 8e5);
        h.SetComposition(1, 100, new[] { At(10, 0), At(11, 2) }, 0, 1, 0);
        for (double ut = 100; ut <= 400; ut += 50) Fly(h, 2, ut, 9e5);
        h.SetComposition(2, 100, new[] { At(20, 0) }, 0, 0, 0);
        h.Destroyed(1, 300, h.Generation);

        var kept = new[]
        {
            KeptOn(1001, 1, 10, 300),
            KeptOn(1002, 1, 10, 299.5),
            /* No craft the history knows carried part 90, and part 10 had not flown by 50. */
            KeptOn(1003, 9, 90, 250),
            KeptOn(1004, 1, 10, 50),
        };
        var save = SaveWithKept(h, 400, kept);

        var ring = LoadWithKept(save, 400, "save/1", out int unreached);
        Check(ring.HoldingRestored && KeptCameraStore.All().Select(r => r.FlightId).SequenceEqual(new uint[] { 1001, 1002 }) && unreached == 2,
            "kept save: after a restart and a load the cameras come back, and only those whose part the history holds");
        Check(PastLens.Find(ring, 1, 10, 270, out _) == UndrawnReason.None && PastLens.Reaches(ring, 1, 10, 300),
            "kept save: what they look into came back with them: the part stands at end-30");

        /* No history kept yet: the scene brings them back and they stay while the save's history is held. */
        var s = new KeptScene(0);
        s.Kept.Held = ring.HoldingRestored;
        Check(s.Kept.Count == 2 && s.Expire(400).Count == 0 && s.Expire(5000).Count == 0, "kept save: they stay while the save's history is held, however old");
        s.Take(withhold: false);
        Check(s.Show(1001, Late(130, 400)) == ShownTimeResult.Ok && s.Capture(1001, 400) is { } first && first.Picture == KeptPicture.Draw && first.Ut == 270,
            "kept save: one is shown end-30 as before the restart");

        /* The holder keeps history again: the hold ends, and they age by its length from their part's end. */
        var keep = new HistoryKeep(seconds => ring.SetKeep(seconds), ring.ReleaseRestored);
        Check(keep.Keep(s.Lock, 150, "m", 0f) && !ring.HoldingRestored, "kept save: the next KeepHistory ends the hold");
        s.Kept.KeptSeconds = keep.Seconds;
        s.Kept.Held = ring.HoldingRestored;
        Check(s.Expire(449.4).Count == 0, "kept save: a camera stays for KeepHistory's seconds after its part ended");
        Check(s.Expire(449.9).SequenceEqual(new uint[] { 1002 }) && s.Kept.IsKept(1001) && s.Expire(450.1).SequenceEqual(new uint[] { 1001 }) && KeptCameraStore.Count == 0,
            "kept save: and then goes, as one kept before the restart would");

        /* Nobody keeps history within the hold: they go with the save's history. */
        ring = LoadWithKept(save, 400, "save/1", out _);
        var quiet = new KeptScene(0);
        quiet.Kept.Held = ring.HoldingRestored;
        Check(quiet.Expire(410).Count == 0, "kept save: held at first");
        ring.ReleaseRestored();
        quiet.Kept.Held = ring.HoldingRestored;
        Check(quiet.Expire(420).Count == 2 && KeptCameraStore.Count == 0, "kept save: and gone once the hold runs out with no history kept");

        /* A save loaded to before a part ended, and one whose history could not be read. */
        LoadWithKept(save, 299.7, "save/1", out unreached);
        Check(KeptCameraStore.All().Select(r => r.FlightId).SequenceEqual(new uint[] { 1002 }), "kept save: a load to before a part ended does not bring its camera");
        var broken = (History: new byte[] { 1, 2, 3 }, save.Kept);
        LoadWithKept(broken, 400, "save/1", out unreached);
        Check(KeptCameraStore.Count == 0 && unreached == 4, "kept save: with no history to look into none come back, as they could only be black");

        /* Another game's cameras never come with its save. */
        LoadWithKept(save, 400, "save/1", out _);
        KeptCameraStore.GameLoaded("save/2");
        Check(KeptCameraStore.Count == 0, "kept save: loading a different game lets them go");

        LoadOrderTests(h, save);

        /* The cap: no more come back than are ever kept. */
        var many = Enumerable.Range(0, 40).Select(i => KeptOn(2000 + (uint)i, 1, 10, 200 + i)).ToList();
        LoadWithKept(SaveWithKept(h, 400, many), 400, "save/1", out _);
        Check(KeptCameraStore.Count == KeptCameras.MaxKept && KeptCameraStore.All()[0].PartEndUt == 239, "kept save: at most the cap come back, the latest-ended");
        KeptCameraStore.Clear();
    }
}
