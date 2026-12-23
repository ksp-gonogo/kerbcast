using System;
using System.Collections.Generic;
using System.Linq;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

var watched = new HashSet<uint>();
var timed = new HashSet<uint>();
var alive = new PartLife { MountAlive = true };
var destroyed = new PartLife();
var deadPart = new PartLife { MountAlive = true, PartDead = true };
var deadCraft = new PartLife { MountAlive = true, CraftDead = true };

KeptCameras Fresh(double seconds = 600)
{
    KeptCameraStore.Clear();
    KeptCameraStore.SceneStarted();
    watched.Clear();
    timed.Clear();
    return new KeptCameras(watched.Contains, timed.Contains) { KeptSeconds = seconds };
}
KeptCameraRecord Record(uint id, double endUt, bool survived = false) =>
    new KeptCameraRecord { FlightId = id, PartEndUt = endUt, PartSurvived = survived, Mount = new KeptMountData { PartName = "p" + id } };
List<uint> Dropped(Action<List<uint>> by)
{
    var ids = new List<uint>();
    by(ids);
    ids.Sort();
    return ids;
}

/* With no history kept, only a missing part or craft ends a camera, and nothing is kept. */
{
    var k = Fresh(0);
    k.PartWillDie(1, 10, true);
    Check(!k.IsGone(1, alive) && !k.IsGone(1, deadPart) && !k.IsGone(1, deadCraft) && k.IsGone(1, destroyed),
        "without history kept a camera ends only when its part's object does");
    Check(!k.KeepOnSwitch(1, destroyed, false, true) && !k.KeepOnSwitch(1, alive, false, true), "and a craft switch disposes it");
    Check(!k.TryKeep(Record(1, 10), out var evicted) && evicted == null && KeptCameraStore.Count == 0, "and nothing is taken in or stored");
}

/* Gone: any one sign is enough. */
{
    var k = Fresh();
    Check(!k.IsGone(1, alive), "a live part is not gone");
    Check(k.IsGone(1, destroyed) && k.IsGone(1, deadPart) && k.IsGone(1, deadCraft), "a missing object, a dead part or a dead craft each make it gone");
    k.PartWillDie(1, 10, true);
    k.PartWillDie(1, 12, true);
    Check(k.IsGone(1, alive) && k.EndUt(1, 13) == 10, "a part about to die is gone from the first time KSP says so");
    Check(k.EndUt(2, 13) == 13, "a part found gone with no warning, as when its craft unloads, ended now");
    Check(k.TryKeep(Record(1, k.EndUt(1, 13)), out _) && k.PartEndUt(1) == 10 && k.IsKept(1), "it is kept with that end");
    Check(double.IsNaN(k.PartEndUt(2)), "a camera not kept has no end");
    k.PartWillDie(3, 20, true);
    k.Drop(3);
    Check(!k.IsGone(3, alive), "a dropped camera's id starts clean");
}

/* A craft switch. */
{
    var k = Fresh();
    Check(!k.KeepOnSwitch(1, alive, onNewCraft: false, lostCraftWreck: false), "a camera on the craft left behind is disposed");
    Check(k.KeepOnSwitch(1, deadPart, false, false), "a camera whose part is gone is kept, before anything else has noticed");
    Check(k.KeepOnSwitch(1, alive, false, lostCraftWreck: true), "a camera still standing on the wreck of a lost craft is kept");
    Check(!k.KeepOnSwitch(1, alive, onNewCraft: true, lostCraftWreck: true), "one on the piece the player now flies is built again there");
    k.TryKeep(Record(2, 5), out _);
    Check(k.KeepOnSwitch(2, alive, true, false), "a kept camera stays through later switches");
    k.KeptSeconds = 0;
    Check(k.KeepOnSwitch(2, alive, true, false), "until it expires, which is what ends it");
}

/* Expiry. */
{
    var k = Fresh(100);
    k.TryKeep(Record(1, 10), out _);
    k.TryKeep(Record(2, 50), out _);
    Check(Dropped(l => k.Expire(110, l)).Count == 0, "a camera is kept for the whole length");
    Check(Dropped(l => k.Expire(110.1, l)).SequenceEqual(new uint[] { 1 }) && !k.IsKept(1) && KeptCameraStore.Count == 1, "and goes, from the store too, just after");
    k.KeptSeconds = 20;
    Check(Dropped(l => k.Expire(110.1, l)).SequenceEqual(new uint[] { 2 }), "a shorter length drops what it no longer covers");
    k.TryKeep(Record(3, 110), out _);
    k.KeptSeconds = 0;
    Check(Dropped(l => k.Expire(110, l)).SequenceEqual(new uint[] { 3 }), "and no length drops everything, however recent");
}

/* The cap. */
{
    var k = Fresh(1e6);
    for (uint id = 1; id <= KeptCameras.MaxKept; id++) k.TryKeep(Record(id, 100 + id), out _);
    timed.Add(1);
    watched.Add(2);
    Check(k.TryKeep(Record(100, 500), out var evicted) && evicted == 3, "past the cap the oldest camera nobody watches and nobody gave an instant goes first");
    Check(k.Count == KeptCameras.MaxKept && !k.IsKept(3) && k.IsKept(100) && KeptCameraStore.Count == KeptCameras.MaxKept && !KeptCameraStore.TryGet(3, out _), "and leaves the store with it");
    Check(k.TryKeep(Record(100, 500), out evicted) && evicted == null, "a camera already kept needs no room");
    foreach (var r in KeptCameraStore.All()) timed.Add(r.FlightId);
    Check(k.TryKeep(Record(101, 501), out evicted) && evicted == 1, "with an instant set on all of them, the oldest unwatched");
    foreach (var r in KeptCameraStore.All()) watched.Add(r.FlightId);
    Check(!k.TryKeep(Record(102, 502), out evicted) && evicted == null && !k.IsKept(102) && k.Count == KeptCameras.MaxKept, "a watched camera is never evicted: the new one is not kept");
    watched.Remove(2);
    Check(!k.TryKeep(new KeptCameraRecord { FlightId = 103, PartEndUt = 5 }, out evicted) && evicted == null && k.IsKept(2), "a camera that could not be captured evicts nobody");
}

/* The part coming back. */
{
    var k = Fresh();
    k.TryKeep(Record(1, 10), out _);
    k.TryKeep(Record(2, 50), out _);
    Check(k.GivesWayTo(1, onFlownCraft: false) && !k.GivesWayTo(9, true), "a live part takes over from its kept camera, and only from a kept one");
    k.TryKeep(Record(5, 30, survived: true), out _);
    Check(!k.GivesWayTo(5, onFlownCraft: false) && k.GivesWayTo(5, onFlownCraft: true), "a wreck's camera, whose part never went, gives way only when the player flies that craft");
    k.Drop(1);
    Check(!k.IsKept(1) && !KeptCameraStore.TryGet(1, out _), "once replaced it is in neither list");
}

/* What a kept camera sends. */
{
    Check(KeptCameras.PictureOf(null, withheld: true, 10) == KeptPicture.Withheld, "with nothing set and withholding on, it is withheld");
    Check(KeptCameras.PictureOf(null, withheld: false, 10) == KeptPicture.PartAbsent, "with nothing set otherwise, its part is absent now");
    Check(KeptCameras.PictureOf(10, true, 10) == KeptPicture.Draw && KeptCameras.PictureOf(3, false, 10) == KeptPicture.Draw, "an instant up to the part's end may be drawn");
    Check(KeptCameras.PictureOf(10.01, true, 10) == KeptPicture.PartAbsent && KeptCameras.PictureOf(double.NaN, false, 10) == KeptPicture.PartAbsent, "one after it, or no instant at all, may not");
}

/* The store across scenes. */
{
    var k = Fresh();
    KeptCameraStore.GameLoaded("save/1");
    k.TryKeep(Record(1, 10), out _);
    k.TryKeep(Record(2, 20), out _);
    KeptCameraStore.Refresh(1, 30, -5, 12);
    KeptCameraStore.Refresh(9, 1, 1, 1);
    KeptCameraStore.SceneEnding();
    Check(!k.TryKeep(Record(3, 25), out _) && !k.IsKept(3) && KeptCameraStore.Count == 2, "a part destroyed by the scene unloading is not kept");
    KeptCameraStore.Refresh(2, 7, 8, 9);
    Check(KeptCameraStore.TryGet(1, out var one) && one.PanYaw == 30 && one.PanPitch == -5 && one.Fov == 12 && KeptCameraStore.TryGet(2, out var two) && two.Fov == 9,
        "where each kept camera points is taken as the scene ends, and adds none");

    KeptCameraStore.SceneStarted();
    KeptCameraStore.GameLoaded("save/1");
    Check(KeptCameraStore.All().Select(r => r.FlightId).SequenceEqual(new uint[] { 2, 1 }), "in the next scene of the same game all are there, the latest first");
    var next = new KeptCameras(watched.Contains, timed.Contains) { KeptSeconds = 600 };
    foreach (var r in KeptCameraStore.All()) next.Adopt(r);
    Check(next.PartEndUt(1) == 10 && next.KeepOnSwitch(2, destroyed, false, false), "and carry on as they were");

    KeptCameraStore.TimeWentBack(15);
    Check(KeptCameraStore.Count == 1 && KeptCameraStore.TryGet(1, out _), "a load to before a part ended drops its camera");
    Check(Dropped(l => next.Expire(30, l)).SequenceEqual(new uint[] { 2 }) && next.IsKept(1), "and the scene that had already brought it back disposes it");
    KeptCameraStore.TimeWentBack(double.NaN);
    Check(KeptCameraStore.Count == 1, "a load at an unknown time drops none by time");
    KeptCameraStore.Expire(700, 600, false);
    Check(KeptCameraStore.Count == 0, "a record too old when the scene starts is dropped");
    KeptCameraStore.Put(Record(4, 700));
    KeptCameraStore.Expire(700, 0, false);
    Check(KeptCameraStore.Count == 0, "and so is every one once history is no longer kept");
    KeptCameraStore.Put(Record(5, 700));
    KeptCameraStore.GameLoaded("save/2");
    Check(KeptCameraStore.Count == 0, "another game's cameras are never brought in");
    Check(!KeptCameraStore.Put(Record(6, double.NaN)) && !KeptCameraStore.Put(null), "a record with no end is refused");
}

/* The record is plain data: nothing in it can hold a game object. */
{
    var seen = new HashSet<Type>();
    var bad = new List<string>();
    void Walk(Type t, string path)
    {
        if (t.IsArray) t = t.GetElementType();
        foreach (var a in t.GetGenericArguments()) Walk(a, path);
        if (!seen.Add(t) || t.IsPrimitive || t.IsEnum || t.Namespace == null || t.Namespace.StartsWith("System", StringComparison.Ordinal)) return;
        if (t.Namespace != "Kerbcast") { bad.Add(path + ": " + t); return; }
        foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
            Walk(f.FieldType, path + "." + f.Name);
    }
    Walk(typeof(KeptCameraRecord), "record");
    Check(bad.Count == 0 && seen.Contains(typeof(ChainNode)), "a stored camera is plain values all the way down");
}

/* The transform chain. */
{
    var half = Math.Sqrt(0.5);
    var quarterY = new DQuat(0, half, 0, half);
    var one = new DVec3(1, 1, 1);
    /* The part hangs under another part, as one with no physics of its own does. */
    var carrier = new Bone("carrier", null, new DVec3(50, 0, 0), quarterY, one);
    var part = new Bone("part", carrier, new DVec3(3, 4, 5), quarterY, one);
    var model = new Bone("model", part, new DVec3(0, 1, 0), DQuat.Identity, new DVec3(2, 2, 2));
    var yaw = new Bone("yaw", model, new DVec3(1, 0, 0), quarterY, one);
    var pitch = new Bone("pitch", yaw, new DVec3(0, 0, 1), DQuat.Identity, one);
    var lens = new Bone("lens", pitch, new DVec3(0, 0.5, 0), DQuat.Identity, one);
    var mount = new Bone("base", model, new DVec3(0, -1, 0), DQuat.Identity, new DVec3(-1, 1, 1));
    var elsewhere = new Bone("elsewhere", null, default, DQuat.Identity, one);

    KeyValuePair<string, Bone> T(string name, Bone b) => new KeyValuePair<string, Bone>(name, b);
    var chain = MountChain.Of(part, new[] { T("lens", lens), T("yaw", yaw), T("pitch", pitch), T("base", mount), T("gone", null), T("elsewhere", elsewhere), T("yaw", mount) }, new BoneReader());

    Check(chain.Nodes.Count == 6 && chain.Nodes[0].Parent == -1, "the camera's and the joints' chains share the transforms they have in common");
    bool ordered = true;
    for (int i = 1; i < chain.Nodes.Count; i++) ordered &= chain.Nodes[i].Parent >= 0 && chain.Nodes[i].Parent < i;
    Check(ordered, "every parent comes before its children");
    Check(!chain.TryFind("gone", out _) && !chain.TryFind("elsewhere", out _) && !chain.TryFind(null, out _) && !chain.TryFind("model", out _), "a transform the part lacks, or that nobody asked for, is not found");
    Check(chain.TryFind("lens", out int l) && chain.Nodes[l].Name == "lens" && chain.TryFind("yaw", out int y) && chain.Nodes[y].Name == "yaw"
        && chain.Nodes[chain.Nodes[l].Parent].Parent == y, "the lens still hangs from its pitch joint, and that from its yaw joint");
    Check(chain.Nodes[0].Position.Magnitude == 0 && chain.Nodes[0].Rotation.W == 1, "the part stands at its own origin, whatever carried it");

    bool Same(DVec3 a, DVec3 b) => (a - b).Magnitude < 1e-12;
    var p = new DVec3(0.1, 0.2, 0.3);
    Check(Same(chain.PointInPart(l, p), InPart(lens, part, p)) && Same(chain.PointInPart(0, p), p), "a point on the lens is where the hierarchy puts it");
    /* lens origin: (0,.5,0)+(0,0,1) turned a quarter about y -> (1,.5,0), +(1,0,0), doubled, +(0,1,0). */
    Check(Same(chain.PointInPart(l, default), new DVec3(4, 2, 0)), "worked by hand: turned at the joint, then scaled by the model");
    Check(Same(chain.DirectionInPart(l, new DVec3(0, 0, 1)), new DVec3(1, 0, 0)), "a direction is turned and never scaled");
    chain.TryFind("base", out int b);
    Check(Same(chain.PointInPart(b, new DVec3(1, 0, 0)), new DVec3(-2, -1, 0)), "a mirrored transform mirrors its points");

    var data = new KeptMountData { Chain = chain, CameraTransformName = "lens", CameraPosition = p };
    Check(data.TryLensInPart(out var at) && Same(at, chain.PointInPart(l, p)), "the lens is found through the camera's own transform");
    data.CameraTransformName = "";
    Check(data.TryLensInPart(out at) && Same(at, p), "or from the part itself when it names none");
    data.CameraTransformName = "gone";
    Check(!data.TryLensInPart(out _), "and not at all when the part lacks it");
    /* Kept with a save: every value comes back, the chain included. */
    var record = new KeptCameraRecord
    {
        FlightId = 2130153158, PartEndUt = 191273.25, PartDestroyed = true, PanYaw = 12.5f, PanPitch = -3.25f, Fov = 41f,
        Mount = new KeptMountData
        {
            PartPersistentId = 4000000001, PartFlightId = 77, PartName = "hc.aerocam", PartTitle = "Aero // {cam}\nline",
            CameraName = null, VesselDisplayName = "LanderB", CraftPersistentId = 3790468094, CraftId = Guid.NewGuid(),
            CameraTransformName = "lens", CameraPosition = new DVec3(0.1, -0.2, 1e-9), CameraForward = new DVec3(0, 0, 1), CameraUp = new DVec3(0, 1, 0),
            DefaultFieldOfView = 60, NearClip = 0.01f, FilterMode = 3, HasZoom = true, FovMin = 5, FovMax = 90, Chain = chain,
        },
    };
    var bytes = KeptCameraSave.Write(record);
    var back = KeptCameraSave.Read(bytes, out string error);
    var bm = back?.Mount;
    var m0 = record.Mount;
    Check(error == null && back != null && back.FlightId == record.FlightId && back.PartEndUt == record.PartEndUt && back.PartDestroyed && !back.PartSurvived
        && back.PanYaw == 12.5f && back.PanPitch == -3.25f && back.Fov == 41f, "save: a kept camera comes back under its id, with its end and its aim");
    Check(bm.PartPersistentId == m0.PartPersistentId && bm.PartFlightId == 77 && bm.PartName == m0.PartName && bm.PartTitle == m0.PartTitle && bm.CameraName == null
        && bm.VesselDisplayName == "LanderB" && bm.CraftPersistentId == m0.CraftPersistentId && bm.CraftId == m0.CraftId && bm.CameraTransformName == "lens"
        && Same(bm.CameraPosition, m0.CameraPosition) && Same(bm.CameraForward, m0.CameraForward) && Same(bm.CameraUp, m0.CameraUp)
        && bm.DefaultFieldOfView == 60 && bm.NearClip == 0.01f && bm.FilterMode == 3 && bm.HasZoom && bm.FovMin == 5 && bm.FovMax == 90,
        "save: and with everything it took from its part, a title no ConfigNode value could carry included");
    bool sameChain = bm.Chain.Nodes.Count == chain.Nodes.Count;
    for (int i = 0; sameChain && i < chain.Nodes.Count; i++)
    {
        var x = chain.Nodes[i];
        var z = bm.Chain.Nodes[i];
        sameChain = x.Name == z.Name && x.Parent == z.Parent && Same(x.Position, z.Position) && Same(x.Scale, z.Scale)
            && x.Rotation.X == z.Rotation.X && x.Rotation.Y == z.Rotation.Y && x.Rotation.Z == z.Rotation.Z && x.Rotation.W == z.Rotation.W;
    }
    Check(sameChain && bm.Chain.TryFind("lens", out int bl) && bl == l && bm.Chain.TryFind("base", out int bb) && bb == b && !bm.Chain.TryFind("gone", out _)
        && Same(bm.Chain.PointInPart(bl, p), chain.PointInPart(l, p)) && bm.TryLensInPart(out var bLens) && record.Mount.TryLensInPart(out var aLens) && Same(bLens, aLens),
        "save: the transform chain stands as it did, so the lens is where it was");
    Check(KeptCameraSave.Write(back).SequenceEqual(bytes), "save: written again it is the same bytes");

    var cut = new byte[bytes.Length - 1];
    Array.Copy(bytes, cut, cut.Length);
    var longer = bytes.Concat(new byte[] { 0 }).ToArray();
    var otherFormat = (byte[])bytes.Clone();
    otherFormat[0] = 99;
    var nanEnd = (byte[])bytes.Clone();
    BitConverter.GetBytes(double.NaN).CopyTo(nanEnd, 1 + 4);
    Check(KeptCameraSave.Read(cut, out error) == null && error != null && KeptCameraSave.Read(longer, out _) == null && KeptCameraSave.Read(otherFormat, out _) == null
        && KeptCameraSave.Read(nanEnd, out _) == null && KeptCameraSave.Read(new byte[0], out _) == null, "save: a damaged record is refused, and nothing throws");
    Check(MountChain.From(new[] { new ChainNode { Parent = -1 }, new ChainNode { Parent = 1 } }, new KeyValuePair<string, int>[0]) == null
        && MountChain.From(new[] { new ChainNode { Parent = 0 } }, new KeyValuePair<string, int>[0]) == null
        && MountChain.From(new[] { new ChainNode { Parent = -1 } }, new[] { new KeyValuePair<string, int>("x", 1) }) == null,
        "save: a chain whose parents or names point out of order is no chain");
}

/* Kept cameras from a save. */
{
    var k = Fresh(0);
    KeptCameraStore.GameLoaded("save/1");
    KeptCameraStore.Put(Record(1, 10));
    KeptCameraStore.Restore("save/1", new[] { Record(2, 50), Record(3, 60), null, new KeptCameraRecord { FlightId = 4, PartEndUt = 70 } });
    Check(KeptCameraStore.All().Select(r => r.FlightId).SequenceEqual(new uint[] { 3, 2 }), "restore: a save's cameras take the place of those held, and a record with no mount is not one");

    KeptCameraStore.Expire(1000, 0, held: true);
    foreach (var r in KeptCameraStore.All()) k.Adopt(r);
    k.Held = true;
    Check(KeptCameraStore.Count == 2 && Dropped(l => k.Expire(1000, l)).Count == 0, "restore: while the save's history is held, its cameras stay with no history kept");
    k.Held = false;
    k.KeptSeconds = 945;
    Check(Dropped(l => k.Expire(1000, l)).SequenceEqual(new uint[] { 2 }) && k.IsKept(3) && KeptCameraStore.Count == 1,
        "restore: once history is kept again they age as any kept camera, from their part's end");
    k.KeptSeconds = 0;
    Check(Dropped(l => k.Expire(1000, l)).SequenceEqual(new uint[] { 3 }) && KeptCameraStore.Count == 0, "restore: and with the hold over and nothing kept, they go");

    var many = new List<KeptCameraRecord>();
    for (uint id = 1; id <= 40; id++) many.Add(Record(id, id));
    many.Add(Record(40, 0));
    KeptCameraStore.Restore("save/1", many);
    Check(KeptCameraStore.Count == KeptCameras.MaxKept && KeptCameraStore.All().Last().FlightId == 40 - KeptCameras.MaxKept + 1 && KeptCameraStore.TryGet(40, out var dup) && dup.PartEndUt == 40,
        "restore: no more than the cap come back, the latest-ended, each id once");

    KeptCameraStore.Restore("save/1", new[] { Record(5, 5) });
    KeptCameraStore.GameLoaded("save/2");
    Check(KeptCameraStore.Count == 0, "restore: a different game loading lets them go");
    KeptCameraStore.Restore("save/2", new[] { Record(6, 6) });
    KeptCameraStore.GameLoaded("save/2");
    Check(KeptCameraStore.All().Select(r => r.FlightId).SequenceEqual(new uint[] { 6 }), "restore: and brings back only its own");
    KeptCameraStore.SceneEnding();
    KeptCameraStore.Restore("save/2", new[] { Record(7, 7) });
    Check(KeptCameraStore.TryGet(7, out _), "restore: a save loads while its scene unloads, and its cameras are still taken in");
    KeptCameraStore.SceneStarted();
    KeptCameraStore.Clear();
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

/* A point on `bone` in `part`'s axes, worked the plain way up the hierarchy. */
static DVec3 InPart(Bone bone, Bone part, DVec3 p)
{
    for (var b = bone; b != part; b = b.Parent)
        p = b.Position + b.Rotation.Rotate(new DVec3(p.X * b.Scale.X, p.Y * b.Scale.Y, p.Z * b.Scale.Z));
    return p;
}

sealed class Bone
{
    public readonly string Name;
    public readonly Bone Parent;
    public readonly DVec3 Position;
    public readonly DQuat Rotation;
    public readonly DVec3 Scale;

    public Bone(string name, Bone parent, DVec3 position, DQuat rotation, DVec3 scale)
    {
        Name = name;
        Parent = parent;
        Position = position;
        Rotation = rotation;
        Scale = scale;
    }
}

readonly struct BoneReader : IChainReader<Bone>
{
    public bool TryParent(Bone node, out Bone parent)
    {
        parent = node.Parent;
        return parent != null;
    }

    public ChainNode Read(Bone b) => new ChainNode { Name = b.Name, Position = b.Position, Rotation = b.Rotation, Scale = b.Scale };
}
