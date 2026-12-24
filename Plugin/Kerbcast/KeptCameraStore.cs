using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * A part camera kept after its part went, or a kerbal camera kept after
     * its kerbal left the scene: enough to build it again under the same id
     * in another scene. A part camera has Mount, a kerbal camera Kerbal.
     */
    internal sealed class KeptCameraRecord
    {
        public uint FlightId;
        public KeptMountData Mount;
        /* The roster name a kerbal camera follows; null for a part camera. */
        public string Kerbal;
        /* The kerbal's persistentID as last seen, for the camera's listing once the roster no longer has it. */
        public uint KerbalPersistentId;
        /* A kerbal camera's label, the craft it was last listed on and where its kerbal last was ("seat" or "eva"). */
        public string CameraName;
        public string VesselName;
        public string CrewLocation;
        /* The last instant the part existed, or was still followed; for a kerbal camera, the last its kerbal was found in the scene. */
        public double PartEndUt;
        /* Kept because the player left its wreck, with the part still standing. */
        public bool PartSurvived;
        /* Kerbcast saw the part destroyed. */
        public bool PartDestroyed;
        public float PanYaw;
        public float PanPitch;
        public float Fov;

        public bool IsCrew => !string.IsNullOrEmpty(Kerbal);
    }

    /*
     * The kept cameras, across scene changes: the cameras themselves end with
     * their scene and are built again from here in the next. A save carries
     * them with the history they look into (Restore). Main-thread only.
     */
    internal static class KeptCameraStore
    {
        private static readonly Dictionary<uint, KeptCameraRecord> s_records = new Dictionary<uint, KeptCameraRecord>();
        private static readonly List<uint> s_scratch = new List<uint>();
        private static string s_game;

        /* A scene is unloading, which destroys every part in it: none of those is a loss, so nothing new is kept. */
        public static bool Closed { get; private set; }

        public static int Count => s_records.Count;

        /* How many times a save's cameras have been taken in, so a scene that brought cameras back before a load knows to look again. */
        public static int Restores { get; private set; }

        public static bool TryGet(uint flightId, out KeptCameraRecord record) => s_records.TryGetValue(flightId, out record);

        /* Every record, the part that ended last first. */
        public static List<KeptCameraRecord> All()
        {
            var all = new List<KeptCameraRecord>(s_records.Values);
            all.Sort((a, b) => a.PartEndUt != b.PartEndUt ? b.PartEndUt.CompareTo(a.PartEndUt) : a.FlightId.CompareTo(b.FlightId));
            return all;
        }

        /* False, with nothing stored, while a scene is unloading or for a camera that could not be captured. */
        public static bool Put(KeptCameraRecord record)
        {
            if (Closed || !Usable(record)) return false;
            s_records[record.FlightId] = record;
            return true;
        }

        /* Where a kept camera points now, taken as its scene ends. A camera not kept before then is not added. */
        public static void Refresh(uint flightId, float yaw, float pitch, float fov)
        {
            if (!s_records.TryGetValue(flightId, out var r)) return;
            r.PanYaw = yaw;
            r.PanPitch = pitch;
            r.Fov = fov;
        }

        public static bool Remove(uint flightId) => s_records.Remove(flightId);

        private static bool Usable(KeptCameraRecord r) =>
            r != null && (r.Mount != null || !string.IsNullOrEmpty(r.Kerbal)) && !double.IsNaN(r.PartEndUt);

        /* A scene load was requested. */
        public static void SceneEnding() => Closed = true;

        public static void SceneStarted() => Closed = false;

        /* A game was loaded, or a scene of it started: another save's cameras go. */
        public static void GameLoaded(string game)
        {
            if (game != s_game) s_records.Clear();
            s_game = game;
        }

        /*
         * The kept cameras of a save just loaded for `game`, in place of any
         * held now: the latest-ended KeptCameras.MaxKept of each kind. Taken in
         * while a scene is unloading too, which is when a save loads.
         */
        public static void Restore(string game, IEnumerable<KeptCameraRecord> records)
        {
            Restores++;
            s_records.Clear();
            s_game = game;
            var all = new List<KeptCameraRecord>();
            foreach (var r in records)
                if (Usable(r)) all.Add(r);
            all.Sort((a, b) => a.PartEndUt != b.PartEndUt ? b.PartEndUt.CompareTo(a.PartEndUt) : a.FlightId.CompareTo(b.FlightId));
            int parts = 0, crew = 0;
            foreach (var r in all)
            {
                if (s_records.ContainsKey(r.FlightId) || (r.IsCrew ? crew : parts) >= KeptCameras.MaxKept) continue;
                s_records[r.FlightId] = r;
                if (r.IsCrew) crew++;
                else parts++;
            }
        }

        /* Time is `ut` again: a part that ended after it has not ended. None go for a time that is not known (NaN). */
        public static void TimeWentBack(double ut) => Drop(r => r.PartEndUt > ut);

        /*
         * Drops what ended further back than `keptSeconds`, and everything when
         * nothing is kept. None go while `held`: a loaded save's history is
         * held whole until the holder says again how much it keeps, and so
         * are the cameras that look into it.
         */
        public static void Expire(double nowUt, double keptSeconds, bool held) => Drop(r => Expired(r.PartEndUt, nowUt, keptSeconds, held));

        internal static bool Expired(double endUt, double nowUt, double keptSeconds, bool held) =>
            !held && (!(keptSeconds > 0) || nowUt - endUt > keptSeconds);

        public static void Clear() => s_records.Clear();

        private static void Drop(Predicate<KeptCameraRecord> gone)
        {
            s_scratch.Clear();
            foreach (var r in s_records.Values) if (gone(r)) s_scratch.Add(r.FlightId);
            foreach (var id in s_scratch) s_records.Remove(id);
        }
    }
}
