using System;
using System.Collections.Generic;
using Kerbcast.Api;

namespace Kerbcast
{
    /* A camera's part as the history has it at one instant, in the ring's frame about State.Body's centre. */
    internal struct PastMount
    {
        /* The craft the part was on then, which may not be the craft it is on now. */
        public uint CraftPid;
        public HistoryState State;
        public Composition Parts;
        public PartRecord Part;

        public DVec3 PartPosition => State.Position
            + State.Attitude.Rotate(new DVec3(Part.Px - Parts.ComX, Part.Py - Parts.ComY, Part.Pz - Parts.ComZ));

        public DQuat PartRotation => (State.Attitude * new DQuat(Part.Qx, Part.Qy, Part.Qz, Part.Qw)).Normalized;
    }

    /*
     * Where a camera stood at a recorded instant and whether that instant can
     * be drawn, from the history alone. Unity-free, and it changes nothing, so
     * ICommand.DrawableAt and the draw ask the same questions of the same code.
     */
    internal static class PastLens
    {
        /* A craft that broke up leaves many; past this many the rest are not looked at. */
        private const int MaxCraft = 256;

        /*
         * The part `partPid` at `ut`, on whichever craft carried it then, by
         * the history's own rule (LightHistory.TryHolderAt): `craftPid`, the
         * craft it is or was last on, or one joined to it by docks and splits.
         * A craft with no such tie does not count, since a relaunch can use a
         * part's id again. None when found, PartAbsent when the record covers
         * `ut` but no such craft had the part, NoRecord when it does not
         * reach that far.
         */
        public static UndrawnReason Find(LightHistory ring, uint craftPid, uint partPid, double ut, out PastMount mount)
        {
            mount = default;
            if (ring == null || partPid == 0 || craftPid == 0 || !(ut >= ring.FloorUt)) return UndrawnReason.NoRecord;
            List<uint> family = null;
            if (ring.TryHolderAt(partPid, ut, out var held) && ring.TryStateAt(held.Track, Math.Max(ut, held.Track.StartUt), out var state)
                && (held.CraftPid == craftPid || (family = Family(ring, craftPid)).Contains(held.CraftPid)))
            {
                mount = new PastMount { CraftPid = held.CraftPid, State = state, Parts = held.Composition, Part = held.Part };
                return UndrawnReason.None;
            }
            foreach (uint pid in family ?? Family(ring, craftPid))
            {
                var life = ring.TrackFor(pid, ut);
                if (life != null && ring.TryStateAt(life, ut, out _)) return UndrawnReason.PartAbsent;
            }
            return UndrawnReason.NoRecord;
        }

        /* Whether the record can place part `partPid` of `craftPid` at any instant up to `endUt`: a kept camera that ended then has something to draw. */
        public static bool Reaches(LightHistory ring, uint craftPid, uint partPid, double endUt)
        {
            if (ring == null) return false;
            double ut = ring.LastHeldUt(partPid, endUt);
            return !double.IsNaN(ut) && Find(ring, craftPid, partPid, ut, out _) == UndrawnReason.None;
        }

        /* `craftPid` and every craft its identity events reach, nearest first. */
        private static List<uint> Family(LightHistory ring, uint craftPid)
        {
            var family = new List<uint> { craftPid };
            for (int i = 0; i < family.Count && family.Count < MaxCraft; i++)
                for (var life = ring.Track(LightHistory.CraftKey(family[i])); life != null; life = ring.EarlierLife(life))
                {
                    Join(family, life.ParentPid);
                    var events = life.Identity;
                    for (int k = 0; k < events.Count; k++)
                        switch (events[k].Kind)
                        {
                            case IdentityKind.SplitFrom:
                            case IdentityKind.SplitOff:
                            case IdentityKind.MergedInto:
                            case IdentityKind.Absorbed:
                                Join(family, events[k].Other);
                                break;
                        }
                }
            return family;
        }

        private static void Join(List<uint> family, uint pid)
        {
            if (pid != 0 && !family.Contains(pid)) family.Add(pid);
        }

        /*
         * Whether an eye may be drawn from, by where it stood at the instant:
         * `distanceM` from its body's centre, on a body of `radiusM` whose air
         * reaches `airM` above that (0 for none). `terrainRadiusM` is how far
         * the body's local ground reaches, 0 for a body without any, and the
         * other two are FarTerrain.SeenAsStock's. `ground` says the picture
         * needs that body's real ground drawn (IPastGround), since the smooth
         * sphere that stands for it from farther away can be well below it.
         * `airDrawn` is whether an eye inside air may be drawn from at all.
         * Nothing here is about now: a body's ground may be loaded or not
         * without changing the answer.
         */
        public static UndrawnReason Ground(HistoryKind kind, double distanceM, double radiusM, double airM, bool airDrawn,
            double terrainRadiusM, double nativeFarM, double stockTerrainToM, out bool ground)
        {
            ground = false;
            if (!(distanceM > 0)) return UndrawnReason.NoRecord;
            double altitude = distanceM - radiusM;
            ground = kind == HistoryKind.Surface
                || (terrainRadiusM > 0 && FarTerrain.SeenAsStock(distanceM, terrainRadiusM, nativeFarM, altitude, stockTerrainToM));
            return !airDrawn && airM > 0 && altitude < airM ? UndrawnReason.InAtmosphere : UndrawnReason.None;
        }

        /* The rotation from the ring's frame to the world's for a lens showing the present: the planetarium's own, bit for bit. */
        public static DQuat PresentToWorld(double x, double y, double z, double w) => new DQuat(x, y, z, w);

        /*
         * The offset stock's scaled space needs for a lens at world place
         * `lens` to be its centre, a scaled place being
         * `world * inverseScale - offset` (ScaledSpace.LocalToScaledSpace).
         */
        public static DVec3 ScaledOffset(DVec3 lens, double inverseScale) => lens * inverseScale;

        /*
         * Where a lens at `eye` draws a craft at `at` when the lens itself is
         * the origin: apart from it as they really are, or on the same ray at
         * a stand-in's farthest and shrunk by `scale`
         * (PictureBoundary.Proxy). The two are subtracted before anything is
         * rounded to a float, so the result is as good a hundred million km
         * from Unity's origin as beside it.
         */
        public static DVec3 Local(DVec3 eye, DVec3 at, out double scale) => PictureBoundary.Proxy(default, at - eye, out scale);

        /*
         * What a past picture is turned by as a whole, about the lens's body:
         * how far the body has spun since the instant,
         * so the body is drawn as it stands now and everything else keeps its
         * place about it. `spin` is the body's, in the world's axes; zero for
         * one that does not rotate.
         */
        public static DQuat BodyTurn(DVec3 spin, double nowUt, double shownUt) =>
            spin.Magnitude > 0 ? DQuat.FromRotationVector(spin * (nowUt - shownUt)) : DQuat.Identity;

        /* The rotation from the ring's frame to the world's for a lens showing the past. */
        public static DQuat PastToWorld(DQuat presentToWorld, DQuat bodyTurn) => (bodyTurn * presentToWorld).Normalized;

        /*
         * Where a past picture puts the bodies above the lens's body: the
         * lens's body is drawn where it is now, at `lensCentre`, so each one
         * above it stands where it stood about it at `shown`. Every entry of
         * `centres` it fills has `has` set. False when an offset cannot be read,
         * and then the instant cannot be drawn.
         */
        public static bool AncestorCentres<TB>(ref TB tree, int lensBody, DVec3 lensCentre, DQuat toWorld, double shown, DVec3[] centres, bool[] has)
            where TB : IBodyTree
        {
            if (lensBody < 0 || lensBody >= centres.Length || lensBody >= has.Length) return false;
            centres[lensBody] = lensCentre;
            has[lensBody] = true;
            int b = lensBody;
            for (int i = 0; i < centres.Length && tree.TryParent(b, out int parent); i++)
            {
                if (parent < 0 || parent >= centres.Length || !tree.TryOffset(b, shown, out var offset)) return false;
                centres[parent] = centres[b] - toWorld.Rotate(offset);
                if (double.IsNaN(centres[parent].Magnitude)) return false;
                has[parent] = true;
                b = parent;
            }
            return true;
        }

        /*
         * Where a past picture puts body `body` as it stood at `at`: the lens's
         * body is drawn where it is now, at `lensCentre`, and everything keeps
         * the place it had about that body at `shown`, turned with the picture.
         * `at` is `shown`, or the earlier instant light left the body. `tree`
         * is in the present world's axes. False when an offset cannot be read.
         */
        public static bool BodyCentre<TB>(ref TB tree, int body, int lensBody, DVec3 lensCentre, DQuat bodyTurn, double shown, double at, out DVec3 centre)
            where TB : IBodyTree
        {
            centre = lensCentre;
            if (body == lensBody) return true;
            int frame = PastInstant.CommonAncestor(ref tree, lensBody, body);
            if (frame < 0 || !PastInstant.TryAbout(ref tree, body, frame, at, out var then)
                || !PastInstant.TryAbout(ref tree, lensBody, frame, shown, out var lens)) return false;
            centre = lensCentre + bodyTurn.Rotate(then - lens);
            return !double.IsNaN(centre.Magnitude);
        }

        /* How far a past picture turns a body from where it points now, as a rotation vector: `seconds` of its own `spin` (negative for the past), then the picture's turn. */
        public static DVec3 BodySpun(DQuat bodyTurn, DVec3 spin, double seconds) =>
            DQuat.RotationVector(DQuat.Identity, (bodyTurn * DQuat.FromRotationVector(spin * seconds)).Normalized);

        /* Whether a sphere of `radiusM` about `centre` stands between `eye` and a point far off at `target`. */
        public static bool Behind(DVec3 eye, DVec3 target, DVec3 centre, double radiusM)
        {
            var dir = (target - eye).Normalized;
            var from = eye - centre;
            double c = DVec3.Dot(from, from) - radiusM * radiusM;
            double b = DVec3.Dot(from, dir);
            return c > 0 && b < 0 && b * b - c > 0;
        }

        /*
         * Stock's fade of the local sunlight, from Sun.LateUpdate: 1 by day, 0
         * by night, for an eye `altitudeM` above a body of `radiusM`, with
         * `up` its up and `sunForward` the way the sunlight travels.
         * `fadeStart` and `fadeEnd` are the Sun component's own.
         */
        public static double DayLight(double altitudeM, double radiusM, DVec3 up, DVec3 sunForward, double fadeStart, double fadeEnd)
        {
            double horizon = -Math.Sin(Math.Acos(radiusM / (radiusM + Math.Max(0, altitudeM))));
            double ratio = 1 - Math.Abs(horizon);
            double full = horizon + fadeStart * ratio;
            double dark = horizon - fadeEnd * ratio;
            double local = -DVec3.Dot(up, sunForward);
            if (full == dark) return local > full ? 1 : 0;
            return Math.Max(0, Math.Min(1, (local - dark) / (full - dark)));
        }
    }
}
