using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

const uint Turret = 1234, TurretPart = 1234, Second = 0x5A5A5A5A, SecondPart = 1234, Other = 77, OtherPart = 78;

/* A turret at yaw 60 and zoom 45 when saved is there after the load. */
{
    var live = new SavedAims();
    live.Note(Turret, TurretPart, 60f, -12.5f, 45f);
    var lines = live.Write(new HashSet<uint> { TurretPart });
    var loaded = new SavedAims();
    Check(loaded.Read(lines) == 0 && loaded.Count == 1, "the save's aims load");
    Check(loaded.TryGet(Turret, out var a) && a.Yaw == 60f && a.Pitch == -12.5f && a.Fov == 45f && a.Part == TurretPart,
        "a camera comes back at the yaw, pitch and zoom it was saved at");
    Check(!loaded.TryGet(Other, out _), "a camera never aimed has nothing to come back to");
}

/* The latest aim is the one saved, and every number survives exactly. */
{
    var live = new SavedAims();
    live.Note(Turret, TurretPart, 10f, 0f, 60f);
    live.Note(Turret, TurretPart, 1f / 3f, -0.1f, 23.456789f);
    var loaded = new SavedAims();
    loaded.Read(live.Write(null));
    Check(loaded.TryGet(Turret, out var a) && a.Yaw == 1f / 3f && a.Pitch == -0.1f && a.Fov == 23.456789f, "the last aim taken is saved, to the bit");
}

/* Two cameras on one part keep their own aims. */
{
    var live = new SavedAims();
    live.Note(Turret, TurretPart, 30f, 0f, 50f);
    live.Note(Second, SecondPart, -30f, 5f, 20f);
    var loaded = new SavedAims();
    loaded.Read(live.Write(new HashSet<uint> { TurretPart }));
    Check(loaded.TryGet(Turret, out var a) && a.Yaw == 30f && loaded.TryGet(Second, out var b) && b.Yaw == -30f && b.Fov == 20f,
        "each camera on a part has its own aim");
}

/* A camera whose part is gone from the game is left out of the save. */
{
    var live = new SavedAims();
    live.Note(Turret, TurretPart, 60f, 0f, 45f);
    live.Note(Other, OtherPart, 15f, 0f, 30f);
    var lines = live.Write(new HashSet<uint> { TurretPart });
    var loaded = new SavedAims();
    loaded.Read(lines);
    Check(lines.Count == 1 && loaded.TryGet(Turret, out _) && !loaded.TryGet(Other, out _), "a destroyed part's camera is not saved");
    Check(live.Write(new HashSet<uint>()).Count == 2 && live.Write(null).Count == 2, "with no parts known every camera is kept");
}

/* A camera on a craft not loaded since the load keeps its aim through the next save. */
{
    var first = new SavedAims();
    first.Note(Other, OtherPart, 15f, 3f, 30f);
    var session = new SavedAims();
    session.Read(first.Write(null));
    session.Note(Turret, TurretPart, 60f, 0f, 45f);
    var again = new SavedAims();
    again.Read(session.Write(new HashSet<uint> { TurretPart, OtherPart }));
    Check(again.TryGet(Other, out var a) && a.Yaw == 15f && a.Pitch == 3f && again.TryGet(Turret, out _),
        "a camera not built since the load is saved again as the load had it");
}

/* A load replaces everything: another save, or a later aim, never leaks in. */
{
    var store = new SavedAims();
    store.Note(Turret, TurretPart, 60f, 0f, 45f);
    var quicksave = store.Write(null);
    store.Note(Turret, TurretPart, -80f, 0f, 10f);
    store.Note(Other, OtherPart, 5f, 0f, 30f);
    store.Read(quicksave);
    Check(store.TryGet(Turret, out var a) && a.Yaw == 60f && a.Fov == 45f, "a quickload brings back the aim at the quicksave, not the one after");
    Check(!store.TryGet(Other, out _), "a camera first aimed after the quicksave starts centred");
    store.Read(new string[0]);
    Check(store.Count == 0, "a save with no aims, as another game or one from before aims were saved, leaves nothing behind");
    store.Note(Turret, TurretPart, 60f, 0f, 45f);
    store.Read(null);
    Check(store.Count == 0, "nor does a save whose scenario has no values at all");
}

/* Lines that cannot be read are skipped; the rest load. */
{
    var store = new SavedAims();
    int unread = store.Read(new[]
    {
        "1 1 10 0 40",
        "",
        "garbage",
        "2 2 10 0",
        "3 3 NaN 0 40",
        "4 4 10 Infinity 40",
        "-5 5 10 0 40",
        "6 6 10,5 0 40",
        "7 7 1e40 0 40",
        "8 8 -20.25 4 35.5",
    });
    Check(unread == 8 && store.Count == 2 && store.TryGet(1, out _) && store.TryGet(8, out var e) && e.Yaw == -20.25f,
        "a broken or non-finite line is left out and the rest still load");
    var live = new SavedAims();
    live.Note(9, 9, float.NaN, 0f, 40f);
    Check(live.Count == 0, "a non-finite aim is never taken");
}

/* Numbers are written the same whatever the player's locale. */
{
    var was = Thread.CurrentThread.CurrentCulture;
    try
    {
        Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
        var live = new SavedAims();
        live.Note(Turret, TurretPart, 12.5f, -3.25f, 47.5f);
        var lines = live.Write(null);
        Check(lines.Count == 1 && lines[0] == "1234 1234 12.5 -3.25 47.5", "a save written under a comma locale uses invariant numbers");
        var loaded = new SavedAims();
        Check(loaded.Read(lines) == 0 && loaded.TryGet(Turret, out var a) && a.Fov == 47.5f, "and reads back under it");
    }
    finally { Thread.CurrentThread.CurrentCulture = was; }
}

/* A saved aim is held to the camera's limits as they are now. */
{
    Check(SavedAims.Within(200f, -170f, 170f) == 170f && SavedAims.Within(-200f, -170f, 170f) == -170f, "a yaw past the travel parks at the limit");
    Check(SavedAims.Within(5f, 10f, 60f) == 10f && SavedAims.Within(90f, 10f, 60f) == 60f, "a zoom past the range parks at its end");
    Check(SavedAims.Within(45f, 10f, 60f) == 45f, "one within the limits is kept as it is");
}

/* The part camera starts from its saved aim and keeps the store up to date; the scenario carries it. */
{
    string dir = Path.Combine(Path.GetDirectoryName(Here()), "..", "Kerbcast");
    string camera = File.ReadAllText(Path.Combine(dir, "KerbcastCamera.cs"));
    string scenario = File.ReadAllText(Path.Combine(dir, "SavedAimsScenario.cs"));
    Check(camera.Contains("_keepsAim = mount is HullcamMountSource") && camera.Contains("SavedAimsScenario.Aims.TryGet(flightId, out var saved)"),
        "only a camera on a live part starts from the save, so command, crew and kept cameras are left alone");
    Check(camera.Contains("SavedAims.Within(saved.Yaw, _pan.YawMin, _pan.YawMax)") && camera.Contains("SavedAims.Within(saved.Fov, FovMin, FovMax)"),
        "a restored aim is held to the camera's limits");
    Check(camera.Contains("_pan?.Steer(_panYawCurrent, _panPitchCurrent);"), "the head is turned to the restored aim as the camera is built");
    Check(camera.Contains("SavedAimsScenario.Aims.Note(FlightId, _partFlightId, _panYawTarget, _panPitchTarget, _fovTarget)"),
        "a live camera's latest aim is what the next save holds");
    Check(scenario.Contains("Aims.Read(node.GetValues(SavedAims.Key))") && scenario.Contains("Aims.Write(PartsInGame())"),
        "the scenario loads and saves the aims");
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

static string Here([CallerFilePath] string path = null) => path;
