using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* What a camera's part looks like now, as the game has it. */
    internal struct PartLife
    {
        public bool MountAlive;
        public bool PartDead;
        public bool CraftDead;
    }

    /* What a kept camera sends for the instant it is asked for. */
    internal enum KeptPicture
    {
        /* The record may have it: the picture decides. */
        Draw,
        /* Black: nobody has given it a time, and the lock's holder asked for that to show nothing. */
        Withheld,
        /* Black: there is no part at that instant, or none now and no instant was given. */
        PartAbsent,
    }

    /*
     * Which part cameras stay once their part is gone, and for how long. The
     * lock's holder asks for it by keeping history; with none kept, nothing
     * here changes what happens to a camera. One per scene. KeptCameraStore
     * holds the same cameras across scenes and is written from here, so the
     * two never disagree. Main-thread only.
     */
    internal sealed class KeptCameras
    {
        public const int MaxKept = 16;

        private readonly Func<uint, bool> _watched;
        private readonly Func<uint, bool> _timed;
        /* When each part was about to die and whether it was being destroyed, by camera, until the camera is kept or dropped. */
        private readonly Dictionary<uint, (double Ut, bool Destroyed)> _dying = new Dictionary<uint, (double Ut, bool Destroyed)>();
        private readonly Dictionary<uint, KeptCameraRecord> _kept = new Dictionary<uint, KeptCameraRecord>();

        /* `watched`: someone wants the camera's frames now. `timed`: it has been given an instant to show. */
        public KeptCameras(Func<uint, bool> watched, Func<uint, bool> timed)
        {
            _watched = watched;
            _timed = timed;
        }

        /* How far back a part may have ended and its camera still be kept, in game seconds. 0 keeps none. */
        public double KeptSeconds { get; set; }
        public bool InForce => KeptSeconds > 0;
        /* A loaded save's history is held whole, and its kept cameras with it, whatever KeptSeconds says. */
        public bool Held { get; set; }

        public int Count => _kept.Count;
        public bool IsKept(uint flightId) => _kept.ContainsKey(flightId);
        /* When the camera's part ended, NaN while it has not. */
        public double PartEndUt(uint flightId) => _kept.TryGetValue(flightId, out var r) ? r.PartEndUt : double.NaN;

        /* Whether Kerbcast saw the camera's part destroyed (PartLosses); false for every other end and for one not known. */
        public bool PartDestroyed(uint flightId) => _kept.TryGetValue(flightId, out var r) && r.PartDestroyed;

        /* The camera's part is about to die. */
        public void PartWillDie(uint flightId, double ut, bool destroyed)
        {
            if (InForce && !_kept.ContainsKey(flightId) && !_dying.ContainsKey(flightId)) _dying[flightId] = (ut, destroyed);
        }

        /*
         * Whether the camera's part no longer exists. KSP leaves the root part
         * of the craft being flown in the scene when it dies, switched off and
         * marked dead, and never says it was destroyed, so the objects alone
         * do not tell.
         */
        public bool IsGone(uint flightId, in PartLife life) =>
            !life.MountAlive || (InForce && (life.PartDead || life.CraftDead || _dying.ContainsKey(flightId)));

        /* When a part found gone at `nowUt` ended. */
        public double EndUt(uint flightId, double nowUt) =>
            _dying.TryGetValue(flightId, out var d) && d.Ut <= nowUt ? d.Ut : nowUt;

        /* Whether a part found gone at `nowUt` was seen being destroyed. */
        public bool WasDestroyed(uint flightId, double nowUt) =>
            _dying.TryGetValue(flightId, out var d) && d.Ut <= nowUt && d.Destroyed;

        /*
         * Whether a camera stays when the player changes craft. One that is
         * not kept is disposed, as every part camera is without history kept.
         * `lostCraftWreck`: the craft the player flew was itself lost, and
         * this part came off it. A part on the craft switched to is built
         * again there.
         */
        public bool KeepOnSwitch(uint flightId, in PartLife life, bool onNewCraft, bool lostCraftWreck)
        {
            if (_kept.ContainsKey(flightId)) return true;
            if (!InForce) return false;
            return IsGone(flightId, life) || (lostCraftWreck && !onNewCraft);
        }

        /*
         * Takes a camera in. False leaves it to be disposed as without history
         * kept: nothing is kept, the scene is unloading, or every kept camera
         * is being watched. `evicted` is a camera to dispose to make room:
         * never a watched one, first those with no instant set, oldest first.
         * Kerbal cameras and part cameras each have MaxKept places, and one
         * only ever makes room among its own kind.
         */
        public bool TryKeep(KeptCameraRecord record, out uint? evicted)
        {
            evicted = null;
            if (record == null) return false;
            _dying.Remove(record.FlightId);
            if (!InForce || KeptCameraStore.Closed) return false;
            bool crew = record.IsCrew;
            if (!_kept.ContainsKey(record.FlightId) && CountOf(crew) >= MaxKept)
            {
                evicted = Spare(crew);
                if (!evicted.HasValue) return false;
            }
            if (!KeptCameraStore.Put(record))
            {
                evicted = null;
                return false;
            }
            if (evicted.HasValue) Drop(evicted.Value);
            _kept[record.FlightId] = record;
            return true;
        }

        private bool _broughtBack;
        private int _restoresSeen;

        /* Whether BringBack has something to do: once a scene, and again whenever a save's cameras are taken in after. */
        public bool BringBackDue => !_broughtBack || _restoresSeen != KeptCameraStore.Restores;

        /* A save's cameras were taken in after this scene first brought its kept cameras back: a game loaded straight into flight reads its save after the scene starts. */
        public bool RestoredSinceBringBack => _broughtBack && _restoresSeen != KeptCameraStore.Restores;

        /*
         * The stored cameras to build again in this scene now, the latest-ended
         * first, each to be Adopted once built. What has expired by the length
         * and hold as they are now goes first, and so does a camera whose id a
         * live one in `existing` has. One already in this scene is not given
         * again.
         */
        public List<KeptCameraRecord> BringBack(double nowUt, IReadOnlyCollection<uint> existing)
        {
            _broughtBack = true;
            _restoresSeen = KeptCameraStore.Restores;
            KeptCameraStore.Expire(nowUt, KeptSeconds, Held);
            var due = new List<KeptCameraRecord>();
            foreach (var r in KeptCameraStore.All())
            {
                if (_kept.ContainsKey(r.FlightId)) continue;
                if (existing != null && Contains(existing, r.FlightId)) KeptCameraStore.Remove(r.FlightId);
                else due.Add(r);
            }
            return due;
        }

        private static bool Contains(IReadOnlyCollection<uint> ids, uint id)
        {
            if (ids is ICollection<uint> c) return c.Contains(id);
            foreach (var x in ids) if (x == id) return true;
            return false;
        }

        /* Takes back a camera built again from the store at the start of a scene. */
        public void Adopt(KeptCameraRecord record) => _kept[record.FlightId] = record;

        private int CountOf(bool crew)
        {
            int n = 0;
            foreach (var r in _kept.Values)
                if (r.IsCrew == crew) n++;
            return n;
        }

        private uint? Spare(bool crew)
        {
            KeptCameraRecord best = null;
            bool bestTimed = false;
            foreach (var r in _kept.Values)
            {
                if (r.IsCrew != crew || _watched(r.FlightId)) continue;
                bool timed = _timed(r.FlightId);
                if (best != null && (timed != bestTimed ? timed
                    : r.PartEndUt != best.PartEndUt ? r.PartEndUt > best.PartEndUt : r.FlightId > best.FlightId)) continue;
                best = r;
                bestTimed = timed;
            }
            return best?.FlightId;
        }

        /*
         * Whether a live part with a kept camera's id takes over from it. The
         * kept one must be disposed before the live one is built: they share a
         * ring file. A wreck's camera is kept with its part still standing, so
         * only the player flying that craft brings the part back.
         */
        public bool GivesWayTo(uint flightId, bool onFlownCraft) =>
            _kept.TryGetValue(flightId, out var r) && (!r.PartSurvived || onFlownCraft);

        /* The camera is gone, however it went. */
        public void Drop(uint flightId)
        {
            _dying.Remove(flightId);
            if (_kept.Remove(flightId)) KeptCameraStore.Remove(flightId);
        }

        /* The cameras to dispose because their part ended too long ago, history is no longer kept, or the store let them
           go: a load or a rewind drops them there first. None go for age while Held. */
        public void Expire(double nowUt, List<uint> into) =>
            DropWhere(r => KeptCameraStore.Expired(r.PartEndUt, nowUt, KeptSeconds, Held) || !KeptCameraStore.TryGet(r.FlightId, out _), into);

        private void DropWhere(Predicate<KeptCameraRecord> gone, List<uint> into)
        {
            if (_kept.Count == 0) return;
            int from = into.Count;
            foreach (var r in _kept.Values) if (gone(r)) into.Add(r.FlightId);
            for (int i = from; i < into.Count; i++) Drop(into[i]);
        }

        /* What a kept camera sends: `shownUt` is the instant it was given, null for none, and `withheld` whether a camera given none is to show nothing. */
        public static KeptPicture PictureOf(double? shownUt, bool withheld, double partEndUt)
        {
            if (!shownUt.HasValue) return withheld ? KeptPicture.Withheld : KeptPicture.PartAbsent;
            return shownUt.Value <= partEndUt ? KeptPicture.Draw : KeptPicture.PartAbsent;
        }
    }
}
