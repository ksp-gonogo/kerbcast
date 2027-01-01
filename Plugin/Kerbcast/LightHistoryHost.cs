using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Kerbcast
{
    /* Feeds the light-time history from the game: samples every craft each
       physics tick through the gate and turns KSP's identity events into ring
       events. Lives for the whole game session on a DontDestroyOnLoad object,
       so scene changes keep the ring. Does nothing while the ring is inactive
       (no reservation, no light speed and nobody asking for history), so a player with no lock holder
       pays nothing.

       The ring's frame is the world's axes with the planetarium's rotation
       taken out: KSP turns the world with the body below about 100 km, and
       Inverse(Planetarium.Rotation) undoes that for positions, velocities and
       attitudes alike. Planetarium.Rotation maps it back. */
    [KSPAddon(KSPAddon.Startup.Instantly, once: true)]
    internal sealed class LightHistoryHost : MonoBehaviour
    {
        private const string Tag = "[Kerbcast][HISTORY]";
        private const float TrimIntervalS = 5f;
        private const float LogIntervalS = 60f;
        private const float WarnIntervalS = 60f;
        /* A craft on rails is checked against the Kepler prediction from its
           last entry this often, in real time and in game time, so a path that
           leaves its conic without any event (a mod that moves or integrates
           craft itself, an edit, a cheat) is sampled by the tolerance gate. On
           its conic it departs from nothing and adds no entries. */
        private const float PackedCheckIntervalS = 0.1f;
        private const double PackedCheckIntervalUt = 60;
        /* How near an orbit's rebuild UT must be to the last tick's to be taken for it. */
        private const double TrackedUtSlackS = 1e-4;
        /* A loaded craft's deploying parts and engines are looked at this often, in real time. */
        private const float StateIntervalS = 0.25f;
        /* A centre of mass taken again at rest this far from the recorded one is logged: more than fuel moves it between ticks. */
        private const float SettleLogM = 0.5f;

        internal static LightHistory History { get; } = new LightHistory();

        /* A mod's request for more history than the picture needs, for the whole process. */
        internal static HistoryKeep Keep { get; } = new HistoryKeep(seconds =>
        {
            History.SetKeep(seconds);
            if (!(seconds > 0)) KeptCameraStore.Clear();
        }, History.ReleaseRestored);

        /* How long a part camera stays after its part, in game seconds: as long as a mod asked for the history to reach. 0 for not at all. */
        internal static double KeptSeconds => Keep.Seconds;

        /* Whether a loaded save's history is still held whole, and the kept cameras saved with it. */
        internal static bool KeptHeld => History.HoldingRestored;

        /* Whether craft `pid` is `ancestor` or came off it, in one split or several. */
        internal static bool CameOff(uint pid, uint ancestor) => pid != 0 && (pid == ancestor || History.CameOff(pid, ancestor));

        /* The save holds at most this much history, as base64 text in slices a ConfigNode value carries easily: more while a mod asks for the history to reach further back. */
        private const int SaveCapChars = 4 * 1024 * 1024;
        private const int KeptSaveCapChars = 32 * 1024 * 1024;
        private static int SaveCap => Keep.Seconds > 0 || History.HoldingRestored ? KeptSaveCapChars : SaveCapChars;
        private const int SaveSliceChars = 16 * 1024;
        /* Game time that may pass after a load before the history turns on and still keep the save's history. */
        private const double RestoredGraceUt = 1;
        /* Real seconds in a ready scene a save's history is held whole for a mod to say again how much it wants kept. */
        private const float RestoredHoldS = 30f;
        /* This session's timeline of the ring: written into every save, and a new one after every load. A
           save carrying the current one was written from this ring since its last load, which already holds
           everything in it, so a scene change does not read it back. */
        private static string s_timeline = NewTimeline();

        private readonly Dictionary<uint, Vessel> _lastSeen = new Dictionary<uint, Vessel>();
        private readonly Dictionary<uint, PackedDue> _nextPackedCheck = new Dictionary<uint, PackedDue>();
        /* The loaded craft whose parts are looked at, each with its modules worth looking at. */
        private readonly Dictionary<uint, WatchedCraft> _watched = new Dictionary<uint, WatchedCraft>();
        /* Craft outside the scene whose saved part states the ring has: they do not change until the craft loads. */
        private readonly HashSet<uint> _savedStates = new HashSet<uint>();
        private long _statesGeneration = -1;
        private bool _savedStatesTaken;
        private readonly Dictionary<int, BodyTicks> _bodyTicks = new Dictionary<int, BodyTicks>();
        /* Each body's orbit as first seen, and when: the Kepler path a body is checked against, kept through scene changes in one game. */
        private readonly Dictionary<int, Orbit> _firstOrbit = new Dictionary<int, Orbit>();
        private readonly Dictionary<int, double> _firstSeenUt = new Dictionary<int, double>();
        private int _firstSeenGame = -1;
        private int _firstSeenBodies = -1;
        /* The planetarium walks the bodies in this order, and each one's offset was written under this rotation. */
        private readonly List<int> _updateOrder = new List<int>();
        private DQuat[] _writtenUnder = new DQuat[0];
        private DQuat _lastRotation;
        private double _lastRotationUt;
        private bool _haveLastRotation;
        /* Entries the tolerance gate added for craft on rails: zero while every craft keeps to its conic. */
        private long _packedDepartures;
        /* Frame shifts too large to be one tick's turn, left unapplied: zero while KSP updates in the order assumed. */
        private long _rejectedShifts;
        private readonly List<PendingEnd> _pendingRecover = new List<PendingEnd>();
        private readonly System.Random _stagger = new System.Random();
        private readonly HashSet<uint> _dirtyComposition = new HashSet<uint>();
        /* Craft whose crew the game says changed (a boarding, an EVA, a transfer): looked at on the next tick. */
        private readonly HashSet<uint> _dirtyCrew = new HashSet<uint>();
        private readonly List<SeatRecord> _crew = new List<SeatRecord>();
        /* Craft whose parts changed last tick: KSP may only now have worked out their new centre of mass. */
        private readonly HashSet<uint> _settling = new HashSet<uint>();
        /* The loaded craft off rails this tick with their states, and whether any of them took an entry (SampleTogether). */
        private readonly List<KeyValuePair<long, HistoryState>> _inPhysics = new List<KeyValuePair<long, HistoryState>>();
        private bool _physicsEntry;
        private int _togetherEntries;
        private readonly List<uint> _due = new List<uint>();
        private readonly List<PendingEnd> _pendingDestroy = new List<PendingEnd>();
        private readonly Dictionary<string, float> _partRadius = new Dictionary<string, float>();
        private readonly HashSet<uint> _present = new HashSet<uint>();
        private int _bodyCount = -1;
        private bool _sceneLoading;
        private bool _reconcilePending;
        private static string s_gameIdentity;
        private float _trimCooldown;
        private float _heldFor;
        private float _logCooldown = LogIntervalS;
        private float _nextWarn;
        private int _suppressedWarnings;

        /* A destroy or recovery waiting for a ready frame, stamped with the ring's generation when it happened. */
        private struct PendingEnd
        {
            public uint Pid;
            public double Ut;
            public int Frame;
            public long Generation;
        }

        private sealed class WatchedCraft
        {
            public Vessel Vessel;
            public int PartCount;
            public float Due;
            /* The next look is the first: what it finds did not come about since the last one. */
            public bool Fresh;
            public readonly List<WatchedModule> Modules = new List<WatchedModule>();
            /* Parts last seen glowing with heat, each owed a record of cooling off. */
            public HashSet<uint> Hot;
            /* Parts last seen rimmed as overheating, each owed a record of the rim going. */
            public HashSet<uint> Edged;
        }

        private struct WatchedModule
        {
            public uint Part;
            public PartStateModule State;
            public PartModule Module;
        }

        private struct PackedDue
        {
            public float Real;
            public double Ut;
        }

        /* A body's last two positions, for a centred velocity at the middle one. */
        private struct BodyTicks
        {
            public int Count;
            public double Ut0, Ut1;
            public DVec3 P0, P1;
            /* How far the body at Ut1 stood from its first-seen orbit. */
            public double OffM;
        }

        private void Awake()
        {
            DontDestroyOnLoad(gameObject);
            History.Rewound += OnRewound;
            History.Aims.Held = id => KeptCameraStore.TryGet(id, out _);
            GameEvents.onGameSceneLoadRequested.Add(OnSceneLoadRequested);
            GameEvents.onLevelWasLoadedGUIReady.Add(OnLevelReady);
            GameEvents.onGameStatePostLoad.Add(OnGameStatePostLoad);
            GameEvents.onVesselGoOnRails.Add(OnGoOnRails);
            GameEvents.onVesselGoOffRails.Add(OnGoOffRails);
            GameEvents.onVesselLoaded.Add(OnLoaded);
            GameEvents.onVesselUnloaded.Add(OnUnloaded);
            GameEvents.onVesselWasModified.Add(OnModified);
            GameEvents.onVesselCrewWasModified.Add(OnCrewModified);
            GameEvents.onVesselPersistentIdChanged.Add(OnPersistentIdChanged);
            GameEvents.onCrewBoardVessel.Add(OnBoard);
            GameEvents.onCrewOnEva.Add(OnEva);
            GameEvents.onVesselsUndocking.Add(OnUndocking);
            GameEvents.onPartDeCoupleNewVesselComplete.Add(OnDecoupled);
            GameEvents.onPartDie.Add(OnPartDie);
            GameEvents.onVesselWillDestroy.Add(OnWillDestroy);
            GameEvents.onVesselRecovered.Add(OnRecovered);
            GameEvents.onVesselTerminated.Add(OnTerminated);
            ApplyDevLightSpeed();
        }

        /* settings.cfg's devLightSpeedMps, honoured only beside the dev marker
           file, never shipped in a release; without the marker the key is not even read. */
        private static void ApplyDevLightSpeed()
        {
            var marker = Path.Combine(KSPUtil.ApplicationRootPath, "GameData", "Kerbcast", "PluginData", "dev");
            if (!File.Exists(marker)) return;
            double mps = KerbcastSettings.Load().DevLightSpeedMps;
            if (!(mps > 0) || double.IsInfinity(mps))
            {
                Debug.Log($"{Tag} dev marker {marker} present, devLightSpeedMps not set: no light speed");
                return;
            }
            History.SetDevLightSpeed(mps);
            Debug.LogWarning($"{Tag} DEV LIGHT SPEED ON: {mps} m/s from devLightSpeedMps, because {marker} exists. "
                + "Kerbcast cameras draw craft and bodies where their arriving light left them, once it is more than a frame old. "
                + "A mod holding the camera lock overrides it only while it sets a speed of its own. Delete the marker for normal play.");
        }

        private void OnDestroy()
        {
            History.Rewound -= OnRewound;
            GameEvents.onGameSceneLoadRequested.Remove(OnSceneLoadRequested);
            GameEvents.onLevelWasLoadedGUIReady.Remove(OnLevelReady);
            GameEvents.onGameStatePostLoad.Remove(OnGameStatePostLoad);
            GameEvents.onVesselGoOnRails.Remove(OnGoOnRails);
            GameEvents.onVesselGoOffRails.Remove(OnGoOffRails);
            GameEvents.onVesselLoaded.Remove(OnLoaded);
            GameEvents.onVesselUnloaded.Remove(OnUnloaded);
            GameEvents.onVesselWasModified.Remove(OnModified);
            GameEvents.onVesselCrewWasModified.Remove(OnCrewModified);
            GameEvents.onVesselPersistentIdChanged.Remove(OnPersistentIdChanged);
            GameEvents.onCrewBoardVessel.Remove(OnBoard);
            GameEvents.onCrewOnEva.Remove(OnEva);
            GameEvents.onVesselsUndocking.Remove(OnUndocking);
            GameEvents.onPartDeCoupleNewVesselComplete.Remove(OnDecoupled);
            GameEvents.onPartDie.Remove(OnPartDie);
            GameEvents.onVesselWillDestroy.Remove(OnWillDestroy);
            GameEvents.onVesselRecovered.Remove(OnRecovered);
            GameEvents.onVesselTerminated.Remove(OnTerminated);
        }

        /* In a scene with vessels and bodies, and the ring is on. */
        private bool Ready() => History.Active && !_sceneLoading && SceneReady;

        /* The scene's craft and clock are in place. */
        internal static bool SceneReady
        {
            get
            {
                if (Planetarium.fetch == null || FlightGlobals.fetch == null) return false;
                var scene = HighLogic.LoadedScene;
                if (scene == GameScenes.FLIGHT) return FlightGlobals.ready;
                return (scene == GameScenes.SPACECENTER || scene == GameScenes.TRACKSTATION)
                    && FlightGlobals.Bodies != null && FlightGlobals.Bodies.Count > 0;
            }
        }

        private static double Ut => Planetarium.GetUniversalTime();

        private static DQuat DeRotation()
        {
            var r = Planetarium.Rotation;
            return new DQuat(r.x, r.y, r.z, r.w).Conjugate;
        }

        private static DVec3 D(Vector3d v) => new DVec3(v.x, v.y, v.z);
        private static DQuat Q(Quaternion q) => new DQuat(q.x, q.y, q.z, q.w);

        private void FixedUpdate()
        {
            try { FixedTick(); }
            finally { RememberRotation(); }
        }

        private void FixedTick()
        {
            if (History.RestoredUt.HasValue && !History.Active && Planetarium.fetch != null && Ut > History.RestoredUt.Value + RestoredGraceUt)
            {
                Debug.Log($"{Tag} game time passed with the history off: the save's history dropped");
                History.DropRestored();
            }
            if (!Ready()) return;
            if (!KerbcastSettings.EnableTelemetry)
            {
                Tick();
                return;
            }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Tick();
            Telemetry.RingTick.Record(Telemetry.Ms(System.Diagnostics.Stopwatch.GetTimestamp() - t0));
        }

        /* One physics tick's sampling: every craft, any body off its Kepler path, and the compositions that changed. */
        private void Tick()
        {
            double ut = Ut;
            CatchUp(ut);
            EnsureBodies();
            if (_pendingRecover.Count > 0)
            {
                foreach (var r in _pendingRecover) History.Recovered(r.Pid, r.Ut, r.Generation);
                _pendingRecover.Clear();
            }
            if (_reconcilePending) Reconcile(ut);
            var deRot = DeRotation();
            float now = Time.realtimeSinceStartup;

            /* Each body is stamped a tick back. */
            ObserveBodies(ut, deRot);
            TakeSpins(deRot);

            if (_statesGeneration != History.Generation)
            {
                /* The ring was cleared or rewound: what it holds of the parts is looked at afresh. */
                _statesGeneration = History.Generation;
                _watched.Clear();
                _savedStates.Clear();
            }
            _savedStatesTaken = false;
            _inPhysics.Clear();
            _physicsEntry = false;

            TakeChangedCompositions(ut, deRot);
            TakeChangedCrews(ut);

            var vessels = FlightGlobals.Vessels;
            for (int i = 0; i < vessels.Count; i++)
            {
                var v = vessels[i];
                if (!Recordable(v)) continue;
                try { SampleVessel(v, ut, deRot, now); }
                catch (Exception ex) { Warn($"sample of '{v.vesselName}' failed: {ex.Message}"); }
                try { TakeStates(v, ut, now); }
                catch (Exception ex) { Warn($"part states of '{v.vesselName}' failed: {ex.Message}"); }
            }
            if (_physicsEntry && _inPhysics.Count > 1)
                foreach (var kv in _inPhysics)
                    if (History.SampleTogether(kv.Key, kv.Value)) _togetherEntries++;
        }

        /* A dead craft KSP keeps for the player to look at has ended: neither its state nor its parts go on the record. */
        private static bool Recordable(Vessel v) => v != null && v.state != Vessel.State.DEAD && v.mainBody != null;

        /*
         * The parts of each craft that changed, with an entry at once for its
         * new centre of mass. Before the tick's samples, which would otherwise
         * overwrite the last one taken about the old centre of mass.
         */
        private void TakeChangedCompositions(double ut, DQuat deRot)
        {
            if (_dirtyComposition.Count == 0 && _settling.Count == 0) return;
            _due.Clear();
            _due.AddRange(_dirtyComposition);
            foreach (var pid in _settling) if (!_dirtyComposition.Contains(pid)) _due.Add(pid);
            _settling.Clear();
            /* Its modules are looked up again, those of parts that came or went. */
            foreach (var pid in _dirtyComposition) _watched.Remove(pid);
            foreach (var pid in _due)
            {
                if (!FlightGlobals.PersistentVesselIds.TryGetValue(pid, out var v) || !Recordable(v) || Lingering(v)) continue;
                try
                {
                    bool changed = _dirtyComposition.Contains(pid)
                        ? TakeComposition(v, ut)
                        : v.loaded && History.MoveCom(pid, ut, v.localCoM.x, v.localCoM.y, v.localCoM.z);
                    if (!changed || v.packed) continue;
                    History.PartsChanged(LightHistory.CraftKey(pid), StateOf(v, ut, deRot));
                    _physicsEntry = true;
                    if (_dirtyComposition.Contains(pid)) _settling.Add(pid);
                }
                catch (Exception ex) { Warn($"parts of '{v.vesselName}' failed: {ex.Message}"); }
            }
            _dirtyComposition.Clear();
        }

        private void Update()
        {
            /* A destroy waits for the next frame, so a recovery or a merge fired
               with it, or from the GUI later in the same frame, names it instead. */
            if (_pendingDestroy.Count > 0 && Ready())
            {
                /* After a load Update can come before any FixedUpdate: rewind
                   first, and the ring drops destroys from the old timeline. */
                CatchUp(Ut);
                int frame = Time.frameCount;
                for (int i = _pendingDestroy.Count - 1; i >= 0; i--)
                {
                    var d = _pendingDestroy[i];
                    if (d.Frame >= frame) continue;
                    History.Destroyed(d.Pid, d.Ut, d.Generation);
                    _pendingDestroy.RemoveAt(i);
                }
            }

            if (!History.HoldingRestored) _heldFor = 0;
            else if (Ready() && (_heldFor += Time.unscaledDeltaTime) > RestoredHoldS)
            {
                History.ReleaseRestored();
                Debug.Log($"{Tag} no mod asked for longer history within {RestoredHoldS:F0} s of the load: the save's history is trimmed to the horizon");
            }

            _trimCooldown -= Time.unscaledDeltaTime;
            if (_trimCooldown <= 0 && Ready())
            {
                _trimCooldown = TrimIntervalS;
                History.Trim(Ut);
                CommandOrders.Trim(History.FloorUt);
            }
            _logCooldown -= Time.unscaledDeltaTime;
            if (_logCooldown <= 0 && History.Active && History.TrackCount > 0)
            {
                _logCooldown = LogIntervalS;
                Debug.Log($"{Tag} tracks={History.TrackCount} entries={History.EntryTotal} bytes={History.Bytes} "
                    + $"horizon={History.HorizonS:F0}s floor={History.FloorUt:F1} bodiesOffKepler={History.BodiesOffKepler} "
                    + $"onRailsDepartures={_packedDepartures} rejectedShifts={_rejectedShifts} togetherEntries={_togetherEntries}");
            }
        }

        private static void CatchUp(double ut)
        {
            if (ut >= History.LatestUt - 1e-6) return;
            Debug.Log($"{Tag} time went back from {History.LatestUt:F2} to {ut:F2}: history after it dropped");
            History.Rewind(ut);
        }

        private void Warn(string message)
        {
            if (Time.realtimeSinceStartup < _nextWarn) { _suppressedWarnings++; return; }
            _nextWarn = Time.realtimeSinceStartup + WarnIntervalS;
            string more = _suppressedWarnings > 0 ? $" ({_suppressedWarnings} more since the last)" : "";
            _suppressedWarnings = 0;
            Debug.LogWarning($"{Tag} {message}{more}");
        }

        /* A vessel object already seen under a track that has ended is the
           ended craft lingering for a tick; any other object under that id is
           a new craft (a relaunch from the same .craft file) and gets a fresh track. */
        private bool Lingering(Vessel v)
        {
            var t = History.Track(LightHistory.CraftKey(v.persistentId));
            return t != null && t.Ended && _lastSeen.TryGetValue(v.persistentId, out var seen) && ReferenceEquals(seen, v);
        }

        private void SampleVessel(Vessel v, double ut, DQuat deRot, float now)
        {
            if (Lingering(v)) return;
            uint pid = v.persistentId;
            long key = LightHistory.CraftKey(pid);
            _lastSeen[pid] = v;

            bool known = History.LastBody(key, out int lastBody);
            int body = v.mainBody.flightGlobalsIndex;
            if (known && lastBody != body && v.packed)
            {
                /* Under warp the tick that sees the change can come long after it. */
                double at = LightHistoryMath.SoiChangeUt(v.orbit.StartUT, v.orbit.epoch, History.Track(key).Last.Ut, ut);
                History.BodyChanged(key, StateOf(v, at, deRot), ut);
                return;
            }

            bool gated = !v.packed;
            if (!gated && known)
            {
                if (!_nextPackedCheck.TryGetValue(pid, out var due))
                {
                    /* Staggered, so a save's craft do not all fall due on one tick. */
                    float offset = (float)_stagger.NextDouble() * PackedCheckIntervalS;
                    _nextPackedCheck[pid] = new PackedDue { Real = now + offset, Ut = ut + offset / PackedCheckIntervalS * PackedCheckIntervalUt };
                    return;
                }
                if (now < due.Real && ut < due.Ut) return;
                _nextPackedCheck[pid] = new PackedDue { Real = now + PackedCheckIntervalS, Ut = ut + PackedCheckIntervalUt };
                gated = true;
            }

            var state = StateOf(v, ut, deRot);
            bool added = History.Sample(key, state, gated, checkAttitude: !v.packed);
            /*
             * Fuel moves the centre of mass without any part event, and a craft
             * loaded from a save starts from the centre of mass the save holds,
             * which may be stale: checked when the gate takes an entry, and
             * every tick between (SettleCom).
             */
            if (v.loaded && !v.packed)
            {
                if (added) History.MoveCom(pid, ut, v.localCoM.x, v.localCoM.y, v.localCoM.z);
                else added = SettleCom(v, key, state, ut);
                _inPhysics.Add(new KeyValuePair<long, HistoryState>(key, state));
                _physicsEntry |= added;
            }
            if (added && v.packed && known) _packedDepartures++;
            var track = History.Track(key);
            if (track != null && track.Compositions.Count == 0) TakeComposition(v, ut);
            /* A craft new to the record, or whose crew a rewind or an older save left it without, has its crew looked at at once. */
            if (track != null && track.HasEntries && track.Seats == null && !track.Ended) TakeCrew(v, ut);
        }

        private void TakeChangedCrews(double ut)
        {
            if (_dirtyCrew.Count == 0) return;
            foreach (var pid in _dirtyCrew)
            {
                if (!FlightGlobals.PersistentVesselIds.TryGetValue(pid, out var v) || !Recordable(v) || Lingering(v)) continue;
                try { TakeCrew(v, ut); }
                catch (Exception ex) { Warn($"crew of '{v.vesselName}' failed: {ex.Message}"); }
            }
            _dirtyCrew.Clear();
        }

        /*
         * Who sits in which seat of the craft: a loaded craft's parts, or a
         * craft outside the scene from its save. A kerbal on EVA, or in an
         * external seat, is in the craft but sits in no cabin (OnFoot).
         */
        private void TakeCrew(Vessel v, double ut)
        {
            _crew.Clear();
            if (v.loaded && v.parts != null)
            {
                foreach (var p in v.parts)
                    if (p != null && p.partInfo != null) AddCrew(p.persistentId, p.partInfo.name, p.protoModuleCrew, v.isEVA);
            }
            else if (v.protoVessel?.protoPartSnapshots != null)
            {
                foreach (var pps in v.protoVessel.protoPartSnapshots)
                    if (pps != null) AddCrew(pps.persistentId, pps.partName, pps.protoModuleCrew, v.isEVA);
            }
            History.ObserveCrew(v.persistentId, ut, _crew);
        }

        private void AddCrew(uint part, string partName, List<ProtoCrewMember> crew, bool eva)
        {
            if (crew == null || crew.Count == 0) return;
            bool onFoot = eva || (partName != null && partName.StartsWith("kerbalEVA", StringComparison.Ordinal));
            foreach (var pcm in crew)
            {
                if (pcm == null || string.IsNullOrEmpty(pcm.name)) continue;
                byte seat = onFoot ? SeatRecord.OnFoot : (byte)Math.Max(0, Math.Min(SeatRecord.OnFoot - 1, pcm.seatIdx));
                _crew.Add(new SeatRecord { Kerbal = pcm.name, Part = part, Seat = seat });
            }
        }

        /*
         * A craft at rest on the ground, or coasting on its conic, takes no
         * entries, so the gate never carries its centre of mass: one taken as
         * a craft is launched or loaded, before KSP has worked out its own
         * (a save's may be stale), or moved since by fuel burned, would hang
         * its parts that far from where they are until it next departs.
         * A change past the tolerance gets an entry of its own, as a change
         * of parts does. True when it did.
         */
        private bool SettleCom(Vessel v, long key, in HistoryState state, double ut)
        {
            var t = History.Track(key);
            if (t == null || t.Compositions.Count == 0) return false;
            var last = t.Compositions[t.Compositions.Count - 1];
            var com = v.localCoM;
            float dx = com.x - last.ComX, dy = com.y - last.ComY, dz = com.z - last.ComZ;
            if (!History.MoveCom(v.persistentId, ut, com.x, com.y, com.z)) return false;
            History.PartsChanged(key, state);
            float moved = Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
            if (moved > SettleLogM)
                Debug.Log($"{Tag} '{v.vesselName}' centre of mass taken again{(v.LandedOrSplashed ? " at rest" : "")}, {moved:F2} m from the one recorded");
            return true;
        }

        /*
         * How the craft's parts look and which engines run. Any loaded craft
         * is looked at, active or not, four times a second; one outside the
         * scene once, from its save, at most one craft a tick. Only changes
         * are kept.
         */
        private void TakeStates(Vessel v, double ut, float now)
        {
            uint pid = v.persistentId;
            if (!v.loaded)
            {
                if (_savedStatesTaken || !_savedStates.Add(pid)) return;
                _savedStatesTaken = true;
                _watched.Remove(pid);
                string failure = PartStates.Observe(History, pid, v.protoVessel, ut);
                if (failure != null) Warn($"a saved part state of '{v.vesselName}' could not be read, the rest were: {failure}");
                return;
            }
            _savedStates.Remove(pid);
            if (v.parts == null || v.rootPart == null || !v.rootPart.started) return;
            if (!_watched.TryGetValue(pid, out var w) || w.Vessel != v || w.PartCount != v.parts.Count)
            {
                var hot = w?.Hot;
                var edged = w?.Edged;
                _watched[pid] = w = Watch(v, now);
                w.Hot = hot;
                w.Edged = edged;
            }
            if (now < w.Due) return;
            /* The first gap is a random part of the interval, so craft do not all fall due on one tick. */
            w.Due = now + (w.Fresh ? (float)_stagger.NextDouble() : 1f) * StateIntervalS;
            /* Crew can leave a seat with no event, as when a part breaks off with a kerbal in it. */
            TakeCrew(v, ut);
            bool fresh = w.Fresh;
            w.Fresh = false;
            for (int i = w.Modules.Count - 1; i >= 0; i--)
            {
                var m = w.Modules[i];
                if (m.Module == null) continue;
                try { PartStates.Observe(History, pid, m.Part, m.State, m.Module, v.packed, fresh, ut); }
                catch (Exception ex)
                {
                    w.Modules.RemoveAt(i);
                    Warn($"{m.State.Name} on '{v.vesselName}' could not be read: {ex.Message}");
                }
            }
            TakeHeat(v, w, fresh, ut);
        }

        /*
         * Each part's glow with heat, while it has one and once more as it
         * cools off: a craft that stays cool costs a comparison a part. The
         * overheating rim the same way, kept only for the craft in control
         * and only while the game's temperature gauges are set to rim parts,
         * since nothing else is ever rimmed.
         */
        private static void TakeHeat(Vessel v, WatchedCraft w, bool fresh, double ut)
        {
            float from = PhysicsGlobals.BlackBodyRadiationMin, to = PhysicsGlobals.BlackBodyRadiationMax;
            bool rims = v == FlightGlobals.ActiveVessel && (GameSettings.TEMPERATURE_GAUGES_MODE & 2) != 0;
            bool edges = rims || (w.Edged != null && w.Edged.Count > 0);
            float threshold = PhysicsGlobals.TemperatureGaugeHighlightThreshold;
            uint pid = v.persistentId;
            var parts = v.parts;
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p == null) continue;
                uint id = p.persistentId;
                float heat = PartHeat.Of(p.skinTemperature, from, to);
                if (heat > 0f)
                {
                    (w.Hot ?? (w.Hot = new HashSet<uint>())).Add(id);
                    History.ObservePartState(pid, id, 0, StateChannel.SkinHeat, heat, fresh, ut);
                }
                else if (w.Hot != null && w.Hot.Remove(id))
                    History.ObservePartState(pid, id, 0, StateChannel.SkinHeat, 0f, false, ut);

                if (!edges) continue;
                /* The game gives a part with no thermal mass no gauge. */
                float edge = rims && p.thermalMass != 0.0
                    ? HeatEdge.Of(p.skinTemperature, p.skinMaxTemp, p.temperature, p.maxTemp, threshold * p.edgeHighlightThresholdMult)
                    : 0f;
                if (edge > 0f)
                {
                    /* The rim comes on at once: none up to now, so nothing before it reads as rimmed. */
                    bool comes = (w.Edged ?? (w.Edged = new HashSet<uint>())).Add(id);
                    if (comes) History.ObservePartState(pid, id, 0, StateChannel.HeatEdge, 0f, false, ut);
                    History.ObservePartState(pid, id, 0, StateChannel.HeatEdge, edge, comes, ut);
                }
                else if (w.Edged != null && w.Edged.Remove(id))
                    History.ObservePartState(pid, id, 0, StateChannel.HeatEdge, 0f, true, ut);
            }
        }

        private static WatchedCraft Watch(Vessel v, float now)
        {
            var w = new WatchedCraft { Vessel = v, PartCount = v.parts.Count, Due = now, Fresh = true };
            foreach (var p in v.parts)
            {
                if (p == null) continue;
                foreach (var m in PartStates.Of(p.partInfo))
                {
                    /* At its place on the prefab, or the first of its name when mods have moved it. */
                    PartModule live = m.Index < p.Modules.Count && p.Modules[m.Index].moduleName == m.Name ? p.Modules[m.Index] : p.Modules[m.Name];
                    if (live != null) w.Modules.Add(new WatchedModule { Part = p.persistentId, State = m, Module = live });
                }
            }
            return w;
        }

        /*
         * Where camera `id` points now, shown by the camera object `camera`;
         * nothing is kept while the ring is off. A camera kept after its part
         * went is steered over a picture of the past, which is not where it
         * pointed: its record ends with its part.
         */
        internal static void RecordAim(uint id, object camera, float yaw, float pitch, float fov)
        {
            if (KeptCameraStore.TryGet(id, out var kept)) History.Aims.EndAt(id, kept.PartEndUt);
            else if (History.Active && Planetarium.fetch != null) History.Aims.Observe(id, camera, Ut, yaw, pitch, fov);
        }

        /* The camera object is gone; what it recorded stays. */
        internal static void EndAim(uint id, object camera)
        {
            if (KeptCameraStore.TryGet(id, out var kept)) History.Aims.EndAt(id, kept.PartEndUt);
            else History.Aims.End(id, camera);
        }

        /* Each body's spin in the ring's axes, read every tick since the world's axes turn while inverse rotation is on. */
        private void TakeSpins(DQuat deRot)
        {
            var list = FlightGlobals.Bodies;
            for (int i = 0; i < list.Count; i++)
            {
                var b = list[i];
                if (b != null) History.SetSpin(b.flightGlobalsIndex, b.rotates ? deRot.Rotate(D(b.angularVelocity)) : default);
            }
        }

        /* The centre of mass about the root part of a craft not in the scene, as its save holds it. */
        private static Vector3 PackedCoM(Vessel v) => v.protoVessel != null ? v.protoVessel.CoM : v.localCoM;

        private HistoryState StateOf(Vessel v, double ut, DQuat deRot)
        {
            var body = v.mainBody;
            var s = new HistoryState { Ut = ut, Body = body.flightGlobalsIndex };
            Quaternion rotation;
            if (v.LandedOrSplashed)
            {
                rotation = v.loaded ? v.transform.rotation : body.bodyTransform.rotation * v.srfRelRotation;
                /* A packed craft's coordinates are its root part's; the ring follows the centre of mass, as a loaded craft's does. */
                Vector3d rel = v.loaded
                    ? v.CoMD - body.position
                    : body.GetWorldSurfacePosition(v.latitude, v.longitude, v.altitude) + (Vector3d)(rotation * PackedCoM(v)) - body.position;
                s.Kind = HistoryKind.Surface;
                s.Position = deRot.Rotate(D(rel));
                s.AngularVelocity = deRot.Rotate(D(body.angularVelocity));
                s.Velocity = DVec3.Cross(s.AngularVelocity, s.Position);
            }
            else
            {
                var o = v.orbit;
                s.Kind = HistoryKind.Conic;
                s.Position = deRot.Rotate(D(o.getRelativePositionAtUT(ut).xzy)) + TrackedShift(v, deRot);
                s.Velocity = deRot.Rotate(D(o.getOrbitalVelocityAtUT(ut).xzy));
                rotation = v.transform.rotation;
                if (!v.packed && v.ReferenceTransform != null)
                {
                    /* The rigid body's rate is relative to the world, which turns
                       with the main body while inverse rotation is on. */
                    Vector3d world = (Vector3d)(v.ReferenceTransform.rotation * (Vector3)v.angularVelocityD);
                    var main = FlightGlobals.currentMainBody;
                    if (main != null && main.inverseRotation) world += main.angularVelocity;
                    s.AngularVelocity = deRot.Rotate(D(world));
                }
            }
            s.Attitude = (deRot * Q(rotation)).Normalized;
            return s;
        }

        /* For a craft off rails whose orbit was rebuilt last tick, the shift that undoes the frame it was rebuilt under. */
        private DVec3 TrackedShift(Vessel v, DQuat deRot)
        {
            var d = v.orbitDriver;
            if (v.packed || d == null || d.updateMode != OrbitDriver.UpdateMode.TRACK_Phys || !_haveLastRotation
                || Math.Abs(d.lastTrackUT - _lastRotationUt) > TrackedUtSlackS) return default;
            var shift = RawTrackedShift(v, deRot, out bool plausible);
            if (plausible) return shift;
            _rejectedShifts++;
            return default;
        }

        /*
         * The orbit's read at its rebuild against the position it was rebuilt
         * from. getRelativePositionAtUT is z up and needs .xzy; orbitDriver.pos
         * is already in world axes, swizzled back at the end of TrackRigidbody.
         */
        private DVec3 RawTrackedShift(Vessel v, DQuat deRot, out bool plausible)
        {
            var d = v.orbitDriver;
            var read = deRot.Rotate(D(v.orbit.getRelativePositionAtUT(d.lastTrackUT).xzy));
            var shift = TrackedFrame.Shift(read, D(d.pos), _lastRotation.Conjugate);
            var body = v.mainBody;
            var spin = body.rotates ? deRot.Rotate(D(body.angularVelocity)) : default;
            plausible = TrackedFrame.Plausible(shift, spin, read, TimeWarp.fixedDeltaTime);
            return shift;
        }

        /*
         * Each body where the game has put it, its position about its parent,
         * against its orbit as first seen. A body another mod moves off that
         * path departs and is sampled into the ring from then on; body.orbit is
         * not trusted to follow it, so a sampled state takes a centred velocity,
         * which needs the tick after: each body is stamped one tick back, and
         * under warp a tick is a long chord, so the gate then adds entries often.
         * A mod that only rewrites a body's elements, keeping its path, departs
         * from nothing. One Kepler read per body per tick.
         */
        private void ObserveBodies(double ut, DQuat deRot)
        {
            if (!WrittenUnder(deRot.Conjugate)) return;
            if (History.Games != _firstSeenGame)
            {
                ForgetFirstSeen();
                _firstSeenGame = History.Games;
            }
            foreach (var b in FlightGlobals.Bodies)
            {
                if (b == null || b.orbit == null || b.referenceBody == null || b.referenceBody == b) continue;
                int index = b.flightGlobalsIndex;
                var written = index < _writtenUnder.Length ? _writtenUnder[index].Conjugate : deRot;
                var p = written.Rotate(D(b.position - b.referenceBody.position));
                if (!_firstOrbit.TryGetValue(index, out var first) || first.referenceBody != b.referenceBody)
                {
                    _firstOrbit[index] = first = new Orbit(b.orbit);
                    _firstSeenUt[index] = ut;
                }
                /* The orbit driver's own read, under the rotation as it stands now, so a body on its path matches to rounding. */
                first.UpdateFromUT(ut);
                double off = (p - deRot.Rotate(D(first.pos.xzy))).Magnitude;
                _bodyTicks.TryGetValue(index, out var k);
                if (k.Count > 0 && !(ut > k.Ut1)) continue;
                if (k.Count >= 2)
                {
                    var s = new HistoryState
                    {
                        Ut = k.Ut1,
                        Body = b.referenceBody.flightGlobalsIndex,
                        Kind = HistoryKind.Conic,
                        Position = k.P1,
                        Velocity = (p - k.P0) * (1.0 / (ut - k.Ut0)),
                        Attitude = DQuat.Identity,
                    };
                    double offM = Math.Max(off, k.OffM);
                    HistoryState? seed = null;
                    if (offM > LightHistoryMath.PositionToleranceM && !History.IsOffKepler(index) && _firstSeenUt.TryGetValue(index, out double seenUt))
                        seed = new HistoryState
                        {
                            Ut = seenUt,
                            Body = s.Body,
                            Kind = HistoryKind.Conic,
                            Position = deRot.Rotate(D(first.getRelativePositionAtUT(seenUt).xzy)),
                            Velocity = deRot.Rotate(D(first.getOrbitalVelocityAtUT(seenUt).xzy)),
                            Attitude = DQuat.Identity,
                        };
                    History.ObserveBody(index, s, offM, seed);
                }
                _bodyTicks[index] = new BodyTicks { Count = Math.Min(k.Count + 1, 2), Ut0 = k.Ut1, P0 = k.P1, Ut1 = ut, P1 = p, OffM = off };
            }
        }

        /*
         * The planetarium rotation each body's offset was written under this
         * tick, from the order the planetarium walked the bodies in and the
         * rotation at the end of the last tick. False when it cannot be told,
         * and the bodies are not observed this tick.
         */
        private bool WrittenUnder(DQuat current)
        {
            var bodies = FlightGlobals.Bodies;
            var sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
            if (bodies == null || sun == null) return false;
            int inverse = -1, max = 0;
            foreach (var b in bodies)
            {
                if (b == null) continue;
                max = Math.Max(max, b.flightGlobalsIndex + 1);
                if (b.inverseRotation) inverse = b.flightGlobalsIndex;
            }
            if (_writtenUnder.Length < max) _writtenUnder = new DQuat[max];
            var walk = new PlanetariumWalk(bodies);
            BodyUpdateOrder.Walk(ref walk, sun.flightGlobalsIndex, _updateOrder);
            return BodyUpdateOrder.Rotations(_updateOrder, inverse, _lastRotation, _haveLastRotation, current, _writtenUnder);
        }

        private void RememberRotation()
        {
            if (Planetarium.fetch == null || _sceneLoading)
            {
                _haveLastRotation = false;
                return;
            }
            var r = Planetarium.Rotation;
            _lastRotation = new DQuat(r.x, r.y, r.z, r.w);
            _lastRotationUt = Ut;
            _haveLastRotation = true;
        }

        private struct PlanetariumWalk : IBodyWalk
        {
            private readonly List<CelestialBody> _bodies;

            public PlanetariumWalk(List<CelestialBody> bodies) { _bodies = bodies; }

            private CelestialBody At(int index) => index >= 0 && index < _bodies.Count ? _bodies[index] : null;
            public int ChildCount(int body) => At(body)?.orbitingBodies?.Count ?? 0;
            public int Child(int body, int i) => At(body).orbitingBodies[i].flightGlobalsIndex;
            public int Parent(int body) => At(body)?.referenceBody != null && At(body).referenceBody != At(body) ? At(body).referenceBody.flightGlobalsIndex : -1;
            public bool Reversed(int body) => At(body)?.orbitDriver != null && At(body).orbitDriver.reverse;
        }

        private void EnsureBodies()
        {
            var list = FlightGlobals.Bodies;
            if (list.Count == _bodyCount) return;
            _bodyCount = list.Count;
            int max = 0;
            foreach (var b in list) if (b != null) max = Math.Max(max, b.flightGlobalsIndex + 1);
            var bodies = new HistoryBody[max];
            for (int i = 0; i < max; i++) bodies[i].Index = -1;
            double reach = 0;
            foreach (var b in list)
            {
                if (b == null) continue;
                bool root = b.orbit == null || b.referenceBody == null || b.referenceBody == b;
                var hb = new HistoryBody
                {
                    Index = b.flightGlobalsIndex,
                    Parent = root ? -1 : b.referenceBody.flightGlobalsIndex,
                    Mu = b.gravParameter,
                    Radius = b.Radius,
                    RotThresholdM = b.inverseRotThresholdAltitude,
                    SoiRadius = root || double.IsNaN(b.sphereOfInfluence) ? double.PositiveInfinity : b.sphereOfInfluence,
                };
                if (!root)
                {
                    var o = b.orbit;
                    hb.MaxOrbitalSpeed = o.PeR > 0
                        ? Math.Sqrt(b.referenceBody.gravParameter * (1 + o.eccentricity) / o.PeR)
                        : o.orbitalSpeed;
                    hb.PeriapsisM = o.PeR > 0 ? o.PeR : 0;
                    /* A planet's reach covers its moons, which stay inside its SOI. */
                    if (b.referenceBody.orbit == null && o.eccentricity < 1)
                        reach = Math.Max(reach, o.ApR + hb.SoiRadius);
                }
                bodies[b.flightGlobalsIndex] = hb;
            }
            History.SetBodies(bodies);
            History.SystemDiameterM = 2 * reach;
            if (list.Count != _firstSeenBodies) ForgetFirstSeen();
            _firstSeenBodies = list.Count;
            Debug.Log($"{Tag} {list.Count} bodies, system diameter {2 * reach / 1e9:F1} Gm, horizon {History.HorizonS:F0} s, "
                + $"memory cap {History.MemoryCapBytes / (1024 * 1024)} MB, bodiesOffKepler={History.BodiesOffKepler}");
        }

        private static string NewTimeline() => Guid.NewGuid().ToString("N");

        /* The ring into a save's scenario node: the slowest speed always, the
           history while the ring has any. A failure saves no history and
           never stops the other scenario modules saving. */
        internal static void SaveTo(ConfigNode node)
        {
            try
            {
                /* A quickload not yet seen by a tick: nothing after now may be written. */
                if (Planetarium.fetch != null) CatchUp(Ut);
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                node.AddValue("format", LightHistory.SaveFormat);
                node.AddValue("timeline", s_timeline);
                var slowest = History.SlowestLightSpeed;
                if (slowest.HasValue) node.AddValue("slowestLightSpeed", slowest.Value.ToString("R", inv));
                node.AddValue("generation", History.Generation);
                if ((!History.Active && !History.RestoredUt.HasValue) || Planetarium.fetch == null) return;
                double ut = Ut;
                var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                int cap = SaveCap;
                var bytes = History.Save(ut, cap / 4 * 3, out double floor, out int dropped);
                if (bytes == null)
                {
                    Debug.LogWarning($"{Tag} history not saved: no single track fits in {cap / 1024} KB");
                    return;
                }
                if (dropped > 0)
                    Debug.LogWarning($"{Tag} history saved in part: {dropped} tracks left out to fit {cap / 1024} KB, "
                        + "those craft are drawn once their light after the load arrives");
                string text = LightHistory.ToSaveText(bytes);
                node.AddValue("ut", ut.ToString("R", inv));
                node.AddValue("floor", floor.ToString("R", inv));
                node.AddValue("bytes", bytes.Length);
                node.AddValue("crc", LightHistory.Crc32(bytes));
                for (int i = 0; i < text.Length; i += SaveSliceChars)
                    node.AddValue("d", text.Substring(i, Math.Min(SaveSliceChars, text.Length - i)));
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Debug.Log($"{Tag} saved {History.TrackCount} tracks, {text.Length / 1024} KB of text, from UT {floor:F1} to {ut:F1} in {ms:F1} ms");
                SaveKept(node, floor, ut);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} history save threw, no history saved: {ex}");
            }
        }

        /*
         * The kept cameras into the save with the history: those whose part
         * ended within it, the latest-ended first, at most as many as are
         * kept. The count is written even when 0, so a load knows the save
         * had its say.
         */
        private static void SaveKept(ConfigNode node, double floor, double ut)
        {
            int count = 0;
            foreach (var r in KeptCameraStore.All())
            {
                if (count >= KeptCameras.MaxKept) break;
                if (r.PartEndUt < floor || r.PartEndUt > ut) continue;
                /* A kerbal camera under a key of its own, which versions that keep only part cameras pass over. */
                if (r.Kerbal != null) node.AddValue(KeptCrewKey, LightHistory.ToSaveText(KeptCameraSave.WriteCrew(r)));
                else if (r.Mount?.Chain != null) node.AddValue(KeptKey, LightHistory.ToSaveText(KeptCameraSave.Write(r)));
                else continue;
                count++;
            }
            node.AddValue(KeptCountKey, count);
            if (count > 0) Debug.Log($"{Tag} saved {count} kept camera(s) with the history");
        }

        private const string KeptKey = "kept";
        private const string KeptCrewKey = "keptCrew";
        private const string KeptCountKey = "keptCameras";

        /*
         * A save's kept cameras, in place of any held now, once its history
         * is loaded: only those whose part the history can still place, as
         * the rest could only ever be black. A save with no count is from
         * before kept cameras were saved and leaves the store as it is.
         */
        private static void LoadKept(ConfigNode node, double loadUt)
        {
            if (!node.HasValue(KeptCountKey)) return;
            var records = new List<KeptCameraRecord>();
            int unread = 0, unreached = 0;
            foreach (string text in node.GetValues(KeptKey))
            {
                KeptCameraRecord r = null;
                string error = null;
                try { r = KeptCameraSave.Read(LightHistory.FromSaveText(text), out error); }
                catch (Exception ex) { error = ex.Message; }
                if (r == null)
                {
                    unread++;
                    Debug.LogWarning($"{Tag} a kept camera in the save could not be read: {error}");
                }
                else if (r.PartEndUt > loadUt || !PastLens.Reaches(History, r.Mount.CraftPersistentId, r.Mount.PartPersistentId, r.PartEndUt)) unreached++;
                else records.Add(r);
            }
            foreach (string text in node.GetValues(KeptCrewKey))
            {
                KeptCameraRecord r = null;
                string error = null;
                try { r = KeptCameraSave.ReadCrew(LightHistory.FromSaveText(text), out error); }
                catch (Exception ex) { error = ex.Message; }
                if (r == null)
                {
                    unread++;
                    Debug.LogWarning($"{Tag} a kept kerbal camera in the save could not be read: {error}");
                }
                else if (r.PartEndUt > loadUt || r.PartEndUt < History.FloorUt) unreached++;
                else records.Add(r);
            }
            KeptCameraStore.Restore(CurrentGameIdentity(), records);
            if (KeptCameraStore.Count > 0 || unread + unreached > 0)
                Debug.Log($"{Tag} loaded {KeptCameraStore.Count} kept camera(s) with the history"
                    + (unreached > 0 ? $", {unreached} left out whose part the history no longer holds" : "")
                    + (unread > 0 ? $", {unread} unreadable" : ""));
        }

        /*
         * The ring from a save's scenario node: the save's history as of the
         * load, or none for a save from before the history was saved, so a
         * distant craft is then not drawn until its past instant passes the
         * load. A node this ring wrote is skipped while the ring still holds
         * all of it. Never throws: the other scenario modules still load.
         */
        internal static void LoadFrom(ConfigNode node)
        {
            var game = HighLogic.CurrentGame;
            double loadUt = game?.flightState != null ? game.flightState.universalTime : double.NaN;
            KeptCameraStore.GameLoaded(CurrentGameIdentity());
            try
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var floats = System.Globalization.NumberStyles.Float;
                if (double.IsNaN(loadUt) && !double.TryParse(node.GetValue("ut"), floats, inv, out loadUt)) loadUt = double.NaN;
                string timeline = node.GetValue("timeline");
                bool sameTimeline = timeline != null && timeline == s_timeline;
                s_timeline = NewTimeline();
                /* A save with no history has no floor: the ring must merely not have changed since. */
                if (!double.TryParse(node.GetValue("floor"), floats, inv, out double floor)) floor = double.PositiveInfinity;
                if (sameTimeline && long.TryParse(node.GetValue("generation"), System.Globalization.NumberStyles.Integer, inv, out long generation)
                    && History.HoldsSave(generation, floor))
                    return;
                KeptCameraStore.TimeWentBack(loadUt);
                if (game != null && s_gameIdentity != null && GameIdentity(game) != s_gameIdentity)
                {
                    Keep.End();
                    History.Clear();
                    s_gameIdentity = GameIdentity(game);
                }
                if (double.TryParse(node.GetValue("slowestLightSpeed"), floats, inv, out double slowest)) History.RestoreSlowest(slowest);

                var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                byte[] bytes = null;
                string error = null;
                var slices = node.GetValues("d");
                if (slices.Length > 0)
                {
                    bytes = LightHistory.FromSaveText(string.Concat(slices));
                    if (!int.TryParse(node.GetValue("bytes"), System.Globalization.NumberStyles.Integer, inv, out int length) || length != bytes.Length)
                        error = $"{bytes.Length} bytes where the save says {node.GetValue("bytes")}";
                    else if (!uint.TryParse(node.GetValue("crc"), System.Globalization.NumberStyles.Integer, inv, out uint crc) || crc != LightHistory.Crc32(bytes))
                        error = "checksum does not match";
                }
                if (error == null) History.Load(bytes, loadUt, out error);
                else History.Load(null, loadUt, out _);
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (error != null) Debug.LogWarning($"{Tag} the save's history could not be read ({error}): starting empty at UT {loadUt:F1}");
                else if (History.LoadNote != null)
                    Debug.LogWarning($"{Tag} loaded {History.TrackCount} tracks, but not how the parts looked or where the cameras pointed ({History.LoadNote})");
                else if (bytes == null) Debug.Log($"{Tag} the save has no history: craft show from their past instants after UT {loadUt:F1}");
                else Debug.Log($"{Tag} loaded {History.TrackCount} tracks, {bytes.Length / 1024} KB, as of UT {loadUt:F1} in {ms:F1} ms");
                if (error == null && History.UnusableEntries > 0)
                    Debug.LogWarning($"{Tag} left out {History.UnusableEntries} saved state(s) with numbers that were not finite; the rest of the history loaded");
                LoadKept(node, loadUt);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} history load threw, starting empty: {ex}");
                History.Load(null, loadUt, out _);
            }
            if (game != null) s_gameIdentity = GameIdentity(game);
        }

        /* Another save's craft, and the slowest speed it set, mean nothing here. */
        private static void CheckGameIdentity()
        {
            var game = HighLogic.CurrentGame;
            if (game == null) return;
            string identity = GameIdentity(game);
            if (s_gameIdentity != null && identity != s_gameIdentity)
            {
                Debug.Log($"{Tag} a different game: history cleared");
                Keep.End();
                History.Clear();
            }
            s_gameIdentity = identity;
        }

        /* Which save is being played, or null with none loaded. */
        internal static string CurrentGameIdentity()
        {
            var game = HighLogic.CurrentGame;
            return game != null ? GameIdentity(game) : null;
        }

        private static string GameIdentity(Game game) => HighLogic.SaveFolder + "/" + game.Seed;

        /* After a load the ring may hold craft the loaded game never had. */
        private void Reconcile(double ut)
        {
            _reconcilePending = false;
            CheckGameIdentity();
            var game = HighLogic.CurrentGame;
            if (game == null) return;
            _present.Clear();
            foreach (var v in FlightGlobals.Vessels) if (v != null) _present.Add(v.persistentId);
            if (game.flightState?.protoVessels != null)
                foreach (var pv in game.flightState.protoVessels) if (pv != null) _present.Add(pv.persistentId);
            int ended = History.EndMissing(_present, ut);
            if (ended > 0) Debug.Log($"{Tag} {ended} craft not in the loaded game ended at UT {ut:F1}");
        }

        /* Whether the craft's part set differs from the last one recorded. */
        private bool TakeComposition(Vessel v, double ut)
        {
            PartRecord[] parts;
            Vector3 com;
            if (v.loaded && v.parts != null && v.parts.Count > 0)
            {
                parts = new PartRecord[v.parts.Count];
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = v.parts[i];
                    parts[i] = Record(p.persistentId, p.partInfo, p.orgPos, p.orgRot);
                }
                com = v.localCoM;
            }
            else if (v.protoVessel?.protoPartSnapshots != null)
            {
                var pps = v.protoVessel.protoPartSnapshots;
                parts = new PartRecord[pps.Count];
                for (int i = 0; i < parts.Length; i++)
                    parts[i] = Record(pps[i].persistentId, pps[i].partInfo, pps[i].position, pps[i].rotation);
                com = v.protoVessel.CoM;
            }
            else return false;
            return History.SetComposition(v.persistentId, ut, parts, com.x, com.y, com.z);
        }

        private PartRecord Record(uint pid, AvailablePart info, Vector3 pos, Quaternion rot) => new PartRecord
        {
            Pid = pid,
            Name = info?.name,
            Px = pos.x, Py = pos.y, Pz = pos.z,
            Qx = rot.x, Qy = rot.y, Qz = rot.z, Qw = rot.w,
            RadiusM = PartRadius(info),
        };

        /* From the prefab's mesh bounds, once per part type. */
        private float PartRadius(AvailablePart info)
        {
            if (info?.partPrefab == null) return 1f;
            if (_partRadius.TryGetValue(info.name, out float cached)) return cached;
            var root = info.partPrefab.transform;
            float rootScale = Mathf.Max(root.lossyScale.x, Mathf.Max(root.lossyScale.y, root.lossyScale.z));
            double r = 0;
            foreach (var mf in info.partPrefab.GetComponentsInChildren<MeshFilter>(true))
                if (mf != null) r = Math.Max(r, MeshReach(root, rootScale, mf.transform, mf.sharedMesh));
            foreach (var sm in info.partPrefab.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (sm != null) r = Math.Max(r, MeshReach(root, rootScale, sm.transform, sm.sharedMesh));
            float radius = (float)Math.Max(r, 0.5);
            _partRadius[info.name] = radius;
            return radius;
        }

        private static double MeshReach(Transform root, float rootScale, Transform t, Mesh mesh)
        {
            if (mesh == null) return 0;
            var s = t.lossyScale;
            float scale = Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z))) / Mathf.Max(rootScale, 1e-6f);
            return root.InverseTransformPoint(t.TransformPoint(mesh.bounds.center)).magnitude + mesh.bounds.extents.magnitude * scale;
        }

        private void RecordEvent(Vessel v, HistoryReason reason)
        {
            if (v == null || v.mainBody == null || !Ready() || Lingering(v)) return;
            try
            {
                double ut = Ut;
                long key = LightHistory.CraftKey(v.persistentId);
                _lastSeen[v.persistentId] = v;
                History.Record(key, StateOf(v, ut, DeRotation()), reason);
                if (History.Track(key).Compositions.Count == 0) TakeComposition(v, ut);
            }
            catch (Exception ex) { Warn($"{reason} entry for '{v.vesselName}' failed: {ex.Message}"); }
        }

        private void OnGoOnRails(Vessel v) => RecordEvent(v, HistoryReason.OnRails);
        private void OnGoOffRails(Vessel v) => RecordEvent(v, HistoryReason.OffRails);
        private void OnLoaded(Vessel v) => RecordEvent(v, HistoryReason.Load);
        private void OnUnloaded(Vessel v) => RecordEvent(v, HistoryReason.Unload);

        private void OnModified(Vessel v)
        {
            if (v == null || !History.Active) return;
            _dirtyComposition.Add(v.persistentId);
            /* A dock moves crew between craft with no crew event of its own. */
            _dirtyCrew.Add(v.persistentId);
        }

        private void OnCrewModified(Vessel v)
        {
            if (v != null && History.Active) _dirtyCrew.Add(v.persistentId);
        }

        /* Fired for a dock or claw merge (absorbed, survivor), and when KSP gives
           a newly added craft a fresh id because its own clashed. Only a survivor
           with history makes it a merge; a fresh id starts its own history. */
        private void OnPersistentIdChanged(uint from, uint to)
        {
            /* A craft arriving under a taken id: the craft that had it keeps its id, its sights and its history. */
            if (VesselIdentity.IsClash(from, to)) return;
            PicturePass.CraftMerged(from, to);
            if (!Ready()) return;
            var survivor = History.Track(LightHistory.CraftKey(to));
            if (survivor == null || survivor.Ended) return;
            History.Merge(from, to, Ut);
            _dirtyComposition.Add(to);
        }

        private void OnBoard(GameEvents.FromToAction<Part, Part> a)
        {
            var kerbal = a.from?.vessel;
            var craft = a.to?.vessel;
            if (kerbal == null || craft == null || !Ready()) return;
            History.Merge(kerbal.persistentId, craft.persistentId, Ut);
            _dirtyComposition.Add(craft.persistentId);
        }

        private void OnEva(GameEvents.FromToAction<Part, Part> a) => Split(a.from?.vessel, a.to?.vessel);
        private void OnUndocking(Vessel from, Vessel to) => Split(from, to);
        private void OnDecoupled(Vessel from, Vessel to) => Split(from, to);

        private void Split(Vessel parent, Vessel child)
        {
            if (parent == null || child == null || !Ready()) return;
            History.Split(parent.persistentId, child.persistentId, Ut);
            _lastSeen[child.persistentId] = child;
            _dirtyComposition.Add(parent.persistentId);
            _dirtyComposition.Add(child.persistentId);
        }

        private void OnPartDie(Part p)
        {
            var v = p?.vessel;
            if (v == null || !Ready()) return;
            History.PartLost(v.persistentId, p.persistentId, Ut);
            _dirtyComposition.Add(v.persistentId);
        }

        private void OnWillDestroy(Vessel v)
        {
            if (v == null || !Ready()) return;
            double ut = Ut;
            CatchUp(ut);
            _pendingDestroy.Add(new PendingEnd { Pid = v.persistentId, Ut = ut, Frame = Time.frameCount, Generation = History.Generation });
        }

        /* A recovery while a scene loads is kept for the first ready tick, so it
           is not later reconciled as merely removed. */
        private void OnRecovered(ProtoVessel pv, bool quick)
        {
            if (pv == null || !History.Active) return;
            if (Ready()) History.Recovered(pv.persistentId, Ut);
            else if (Planetarium.fetch != null)
                _pendingRecover.Add(new PendingEnd { Pid = pv.persistentId, Ut = Ut, Frame = Time.frameCount, Generation = History.Generation });
        }

        private void OnTerminated(ProtoVessel pv)
        {
            if (pv == null || !Ready()) return;
            CatchUp(Ut);
            History.Destroyed(pv.persistentId, Ut, History.Generation);
        }

        private void OnRewound(double ut)
        {
            ForgetFirstSeen(ut);
            _bodyTicks.Clear();
            _nextPackedCheck.Clear();
            KeptCameraStore.TimeWentBack(ut);
        }

        private void OnGameStatePostLoad(ConfigNode node)
        {
            _reconcilePending = true;
            ForgetFirstSeen(double.NegativeInfinity);
        }

        /*
         * Forgets the first sight of each body not yet off its Kepler path that
         * came after `ut`, so it is seen afresh from there; every first sight
         * with no `ut`. A latched body keeps it: its track already starts there.
         */
        private void ForgetFirstSeen(double ut = double.NaN)
        {
            if (double.IsNaN(ut))
            {
                _firstOrbit.Clear();
                _firstSeenUt.Clear();
                return;
            }
            _forget.Clear();
            foreach (var kv in _firstSeenUt)
                if (kv.Value > ut && !History.IsOffKepler(kv.Key)) _forget.Add(kv.Key);
            foreach (int i in _forget)
            {
                _firstOrbit.Remove(i);
                _firstSeenUt.Remove(i);
            }
        }

        private readonly List<int> _forget = new List<int>();

        private void OnSceneLoadRequested(GameScenes scene)
        {
            _sceneLoading = true;
            _pendingDestroy.Clear();
            _dirtyComposition.Clear();
            _settling.Clear();
            _lastSeen.Clear();
            _nextPackedCheck.Clear();
            _bodyTicks.Clear();
            _watched.Clear();
            _savedStates.Clear();
        }

        private void OnLevelReady(GameScenes scene)
        {
            _sceneLoading = false;
            _bodyCount = -1;
            _heldFor = 0;
            _reconcilePending = true;
            CheckGameIdentity();
            /* The ring reads the reservation itself, so a scene where the cameras are switched off still keeps a save's history. */
            try { LockReservationStore.CheckLapse(); }
            catch (Exception ex) { Debug.LogWarning($"{Tag} reservation read threw: {ex.Message}"); }
        }
    }

    /* The holder's light speed for code that needs a light time but must not
       read the ring's truth. Null while delay is off. */
    internal static class LightTime
    {
        public static double? LightSpeed => LightHistoryHost.History.LightSpeed;
    }
}
