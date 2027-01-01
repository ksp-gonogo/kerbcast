using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Kerbcast
{
    /*
     * A camera network a viewer saved with the game. Its slot fixes its
     * camera's flightId (CameraId.NetworkWireId) for the life of the save.
     * A network a mod made in game is listed beside these with Owner set; it
     * is never stored.
     */
    internal sealed class SavedNetwork
    {
        public string NetworkId = "";
        public int Slot;
        public string Name = NetworkMath.DefaultName;
        /* The craft it watches; 0 for the active vessel. */
        public uint WatchPersistentId;
        /* The craft networks.cfg keeps for the watch until the game saves the merge that moved it; 0 with none pending. */
        public uint WatchUnsavedMergeOf;
        public List<SavedVantage> Vantages = new List<SavedVantage>();
        /* Null for a network of named vantages only. */
        public NetworkRule Rule;
        /* The craft Rule matches now, after the named vantages and within NetworkMath.MaxVantages of them; never stored. */
        public List<uint> RuleMembers = new List<uint>();
        /* Craft Rule matches that the limit left out. */
        public int RuleMembersOmitted;
        /* NaN keeps the game's default. */
        public double MinHoldUt = double.NaN, MinHoldRealSeconds = double.NaN, MarginStops = double.NaN;
        /* Bumps on every change; a viewer's retarget bumps only this. */
        public uint Revision;
        /* The revision of the last save from a form, which an edit must not predate. */
        public uint ContentRevision;
        /* The token of the request that created it, so a repeat of that request finds it rather than making another. */
        public string CreateToken;
        /* Set only on a mod's network, listed read only, with the camera it runs as. */
        public string Owner;
        public uint HostFlightId;

        public uint FlightId => Owner != null ? HostFlightId : CameraId.NetworkWireId(Slot);

        public bool HasOptions => !double.IsNaN(MinHoldUt) || !double.IsNaN(MinHoldRealSeconds) || !double.IsNaN(MarginStops);

        public NetworkTuning Tuning
        {
            get
            {
                var t = NetworkTuning.Default;
                if (!double.IsNaN(MinHoldUt)) t.MinHoldUt = MinHoldUt;
                if (!double.IsNaN(MinHoldRealSeconds)) t.MinHoldRealSeconds = MinHoldRealSeconds;
                if (!double.IsNaN(MarginStops)) t.MarginStops = MarginStops;
                return t;
            }
        }

        /* What the camera cuts between: the named vantages, then a craft vantage for each rule member. */
        public List<SavedVantage> Members()
        {
            var all = new List<SavedVantage>(Vantages.Count + RuleMembers.Count);
            all.AddRange(Vantages);
            foreach (var pid in RuleMembers) all.Add(new SavedVantage { Vantage = CommandVantage.Vessel(pid) });
            return all;
        }

        /* Takes the rule's matches among `craft` (NetworkRuleMembers.Match). True when the members changed. */
        public bool SetRuleMembers(List<RuleCraft> craft)
        {
            int left = 0;
            var next = Rule == null ? new List<uint>() : NetworkRuleMembers.Match(Rule, Vantages, craft, out left);
            bool changed = left != RuleMembersOmitted || next.Count != RuleMembers.Count;
            for (int i = 0; !changed && i < next.Count; i++) changed = next[i] != RuleMembers[i];
            RuleMembers = next;
            RuleMembersOmitted = left;
            return changed;
        }

        /*
         * What a saved watch does as its camera starts. A scene's camera list
         * is built before KSP has put the save's craft in place (a quickload's
         * are not even in the game state yet), so a craft not found by then
         * says nothing until the scene's craft are loaded.
         */
        public static SavedWatchStart WatchAtStart(uint watch, bool craftKnown, bool sceneCraftLoaded) =>
            watch == 0 ? SavedWatchStart.None
            : craftKnown ? SavedWatchStart.Aim
            : sceneCraftLoaded ? SavedWatchStart.Missing
            : SavedWatchStart.Wait;

        /*
         * How an edit reaches the camera. A running one takes every edit, a
         * rename included, in place. A browser may edit under a held command
         * lock, but the live aim stays the holder's: the edit is stored, its
         * watch is not applied, and a rebuild keeps what the holder set.
         */
        public static SavedNetworkEditPlan PlanEdit(SavedNetwork before, SavedNetwork after, bool running, bool lockHeld)
        {
            bool rebuild = !running;
            return new SavedNetworkEditPlan
            {
                Rebuild = rebuild,
                ApplyWatch = !rebuild && !lockHeld && before.WatchPersistentId != after.WatchPersistentId,
                CarryLiveAim = lockHeld,
            };
        }
    }

    internal struct SavedNetworkEditPlan
    {
        /* The camera is destroyed and started again under its flightId. */
        public bool Rebuild;
        /* The edited watch becomes the camera's live aim. */
        public bool ApplyWatch;
        /* A rebuild restores the camera's current aim and zoom rather than starting on the saved watch. */
        public bool CarryLiveAim;
    }

    internal enum SavedWatchStart { None, Aim, Wait, Missing }

    /* One craft in the game, as much of it as a NetworkRule asks about. */
    internal struct RuleCraft
    {
        public uint PersistentId;
        /* Its VesselType's name. */
        public string VesselType;
        public bool RelayAntenna;
        public string Name;
    }

    internal static class NetworkRuleMembers
    {
        /* Reused by every Match: rules are matched on the main thread only. */
        private static readonly HashSet<uint> Taken = new HashSet<uint>();

        /*
         * The craft `rule` takes in, by persistentId. A craft already named
         * as a vantage is counted once, as named. Matches go in persistentId
         * order, so the same craft give the same list in every scene, and
         * stop where they would take the network past
         * NetworkMath.MaxVantages; `omitted` counts the rest.
         */
        public static List<uint> Match(NetworkRule rule, IList<SavedVantage> named, List<RuleCraft> craft, out int omitted)
        {
            omitted = 0;
            var members = new List<uint>();
            if (rule == null || craft == null) return members;
            var taken = Taken;
            taken.Clear();
            foreach (var sv in named)
                if (sv.Vantage.Kind == CommandVantageKind.Vessel) taken.Add(sv.Vantage.PersistentId);
            for (int i = 0; i < craft.Count; i++)
            {
                var c = craft[i];
                if (c.PersistentId != 0 && rule.Matches(c.VesselType, c.RelayAntenna, c.Name) && taken.Add(c.PersistentId)) members.Add(c.PersistentId);
            }
            taken.Clear();
            members.Sort();
            int room = Math.Max(0, NetworkMath.MaxVantages - named.Count);
            if (members.Count > room)
            {
                omitted = members.Count - room;
                members.RemoveRange(room, omitted);
            }
            return members;
        }
    }

    /* Saved networks whose watched craft could not be found while their scene loaded, each with the craft it waits for. */
    internal sealed class SavedWatchWaits
    {
        private readonly Dictionary<string, uint> _waiting = new Dictionary<string, uint>();

        public bool Any => _waiting.Count > 0;

        public void Add(SavedNetwork n) => _waiting[n.NetworkId] = n.WatchPersistentId;

        /* Ends every wait and returns the networks to settle: one since deleted or given another watch has nothing left to wait for. */
        public List<SavedNetwork> Take(Func<string, SavedNetwork> find)
        {
            var settle = new List<SavedNetwork>(_waiting.Count);
            foreach (var wait in _waiting)
            {
                var n = find(wait.Key);
                if (n != null && n.WatchPersistentId == wait.Value) settle.Add(n);
            }
            _waiting.Clear();
            return settle;
        }
    }

    /* The answer to one save or delete, sent back by the client's token. */
    internal struct SavedNetworkOutcome
    {
        public string Token;
        public bool Ok;
        public string NetworkId;
        public string Code;
        public string Text;
        /* Unix milliseconds when it was decided, so a sidecar that restarts can still send a recent one. */
        public long AtMs;

        public static SavedNetworkOutcome Refused(string token, string networkId, string code, string text) =>
            new SavedNetworkOutcome { Token = token, Ok = false, NetworkId = networkId, Code = code, Text = text };
    }

    /*
     * Every saved network of one save, Unity-free: validation, slots,
     * revisions, the networks.cfg text and the global.networks.json body.
     * The in-game NetworkStore loads and writes it and runs the cameras.
     */
    internal sealed class SavedNetworkSet
    {
        public const string FileName = "networks.cfg";
        public const string JsonFileName = "global.networks.json";
        public const int MaxNameLength = 48;
        /* Outcomes kept in the JSON file for the sidecar to pick up. */
        public const int OutcomesKept = 64;

        private readonly List<SavedNetwork> _networks = new List<SavedNetwork>();
        /* Networks this version cannot read (a newer one wrote them), written back as they were. */
        private readonly List<CfgNode> _kept = new List<CfgNode>();
        private readonly HashSet<int> _keptSlots = new HashSet<int>();
        /* Whether a camera still wears a slot's id though no network here has it: one deleted a moment ago, showing an earlier instant. Null for never. */
        public Func<uint, bool> InUse { get; set; }
        private readonly List<SavedNetworkOutcome> _outcomes = new List<SavedNetworkOutcome>();
        private int _nextSlot;
        /* This scene's craft merges by absorbed id, kept after a game save so a form opened before the dock still resolves. */
        private readonly Dictionary<uint, MergeAlias> _merges = new Dictionary<uint, MergeAlias>();

        private struct MergeAlias
        {
            public uint Survivor;
            public bool InSave;
        }

        public IReadOnlyList<SavedNetwork> Networks => _networks;
        public IReadOnlyList<SavedNetworkOutcome> Outcomes => _outcomes;

        public SavedNetwork Find(string networkId)
        {
            if (string.IsNullOrEmpty(networkId)) return null;
            foreach (var n in _networks)
                if (n.NetworkId == networkId) return n;
            return null;
        }

        public SavedNetwork FindByFlightId(uint flightId)
        {
            foreach (var n in _networks)
                if (n.FlightId == flightId) return n;
            return null;
        }

        /* A token keeps one entry: a repeat replaces it with a strictly later atMs, which is how the sidecar tells a new answer from one it has sent. */
        public void Record(SavedNetworkOutcome outcome, long atMs)
        {
            if (string.IsNullOrEmpty(outcome.Token)) return;
            int earlier = _outcomes.FindIndex(o => o.Token == outcome.Token);
            if (earlier >= 0)
            {
                atMs = Math.Max(atMs, _outcomes[earlier].AtMs + 1);
                _outcomes.RemoveAt(earlier);
            }
            outcome.AtMs = atMs;
            _outcomes.Add(outcome);
            if (_outcomes.Count > OutcomesKept) _outcomes.RemoveAt(0);
        }

        /*
         * Validates and applies a save. `before` is a copy of the network as
         * it stood (null on create) and `saved` the network now stored; both
         * null when refused. `newId` makes a fresh networkId.
         */
        public SavedNetworkOutcome Save(CommandCameraRequest r, Func<string> newId, out SavedNetwork before, out SavedNetwork saved)
        {
            before = null;
            saved = null;
            string token = r.Token;
            if (r.RefusalCode != null) return SavedNetworkOutcome.Refused(token, r.NetworkId, r.RefusalCode, r.RefusalText);
            if (r.NetworkId.Length == 0 && !string.IsNullOrEmpty(token))
                foreach (var made in _networks)
                    if (made.CreateToken == token) return new SavedNetworkOutcome { Token = token, Ok = true, NetworkId = made.NetworkId };
            var existing = r.NetworkId.Length > 0 ? Find(r.NetworkId) : null;
            if (r.NetworkId.Length > 0 && existing == null)
                return SavedNetworkOutcome.Refused(token, r.NetworkId, SavedNetworkCodes.NotFound, "no saved network with that id");
            /* A viewer's retarget since the form opened is not a conflict: the form's save carries its own watch. */
            if (existing != null && r.BaseRevision >= 0 && (r.BaseRevision < existing.ContentRevision || r.BaseRevision > existing.Revision))
                return SavedNetworkOutcome.Refused(token, r.NetworkId, SavedNetworkCodes.Stale,
                    $"the network changed since revision {r.BaseRevision}; it is at {existing.Revision}");
            /* An edit that does not name a rule keeps the stored one, so a client that knows nothing of rules never drops one. */
            if (existing != null && !r.RuleGiven)
            {
                r.Rule = existing.Rule;
                r.RuleGiven = true;
            }
            var refused = Check(r);
            if (refused != null) return SavedNetworkOutcome.Refused(token, r.NetworkId, refused[0], refused[1]);
            int slot = existing != null ? existing.Slot : FreeSlot();
            if (slot < 0) return SavedNetworkOutcome.Refused(token, null, SavedNetworkCodes.Full, "every network slot is taken");

            var n = existing ?? new SavedNetwork { NetworkId = newId(), Slot = slot, CreateToken = string.IsNullOrEmpty(token) ? null : token };
            if (existing != null) before = Copy(existing);
            n.Name = CleanName(r.Name);
            uint priorWatch = n.WatchPersistentId, priorWatchMerge = n.WatchUnsavedMergeOf;
            var priorVantages = n.Vantages;
            n.WatchPersistentId = ThroughMerges(r.Aim?.PersistentId ?? 0, out uint watchMerge);
            /* A form sending the survivor, as the published definition shows it, leaves a pending merge pending. */
            n.WatchUnsavedMergeOf = watchMerge != 0 ? watchMerge : n.WatchPersistentId == priorWatch ? priorWatchMerge : 0;
            n.Vantages = new List<SavedVantage>(r.Vantages.Count);
            foreach (var v in r.Vantages)
            {
                var vantage = v.Vantage;
                uint merge = 0;
                if (vantage.Kind == CommandVantageKind.Vessel)
                {
                    uint live = ThroughMerges(vantage.PersistentId, out merge);
                    if (live != vantage.PersistentId) vantage = CommandVantage.Vessel(live);
                    if (merge == 0) merge = PendingMergeOf(priorVantages, live);
                }
                n.Vantages.Add(new SavedVantage { Vantage = vantage, Label = CleanLabel(v.Label), Fallback = v.Fallback, UnsavedMergeOf = merge });
            }
            n.Rule = r.Rule?.Cleaned();
            if (n.Rule == null)
            {
                n.RuleMembers = new List<uint>();
                n.RuleMembersOmitted = 0;
            }
            n.MinHoldUt = r.MinHoldUt;
            n.MinHoldRealSeconds = r.MinHoldRealSeconds;
            n.MarginStops = r.MarginStops;
            n.Revision = existing != null ? existing.Revision + 1 : 1;
            n.ContentRevision = n.Revision;
            if (existing == null)
            {
                _networks.Add(n);
                _nextSlot = (slot + 1) % CameraId.NetworkSlots;
            }
            saved = n;
            return new SavedNetworkOutcome { Token = token, Ok = true, NetworkId = n.NetworkId };
        }

        /*
         * Undoes a Save or Delete whose effect could not be kept (its camera
         * refused, or the file could not be written): `saved` with `before`
         * null is a create to remove, with `before` set an edit to revert,
         * and `removed` a delete to put back where it was.
         */
        public void Undo(SavedNetwork before, SavedNetwork saved, SavedNetwork removed = null, int removedAt = -1)
        {
            if (removed != null)
            {
                _networks.Insert(Math.Max(0, Math.Min(removedAt, _networks.Count)), removed);
                return;
            }
            if (saved == null) return;
            if (before == null)
            {
                _networks.Remove(saved);
                return;
            }
            CopyInto(before, saved);
        }

        public int IndexOf(SavedNetwork n) => _networks.IndexOf(n);

        public SavedNetworkOutcome Delete(CommandCameraRequest r, out SavedNetwork removed)
        {
            removed = Find(r.NetworkId);
            if (removed == null)
                return SavedNetworkOutcome.Refused(r.Token, r.NetworkId, SavedNetworkCodes.NotFound, "no saved network with that id");
            _networks.Remove(removed);
            return new SavedNetworkOutcome { Token = r.Token, Ok = true, NetworkId = removed.NetworkId };
        }

        /* A viewer pointed the network's camera at a craft (or back at the active vessel): the saved watch follows. True when it changed. */
        public bool SetWatch(uint flightId, uint persistentId) => SetWatch(flightId, persistentId, out _, out _);

        /* SetWatch with what Undo needs if the change cannot be kept. */
        public bool SetWatch(uint flightId, uint persistentId, out SavedNetwork before, out SavedNetwork saved)
        {
            before = null;
            saved = FindByFlightId(flightId);
            if (saved == null || saved.WatchPersistentId == persistentId)
            {
                saved = null;
                return false;
            }
            before = Copy(saved);
            saved.WatchPersistentId = persistentId;
            saved.WatchUnsavedMergeOf = 0;
            saved.Revision++;
            return true;
        }

        /* Every network with a craft to watch. */
        public IEnumerable<SavedNetwork> Watching()
        {
            foreach (var n in _networks)
                if (n.WatchPersistentId != 0) yield return n;
        }

        /*
         * A dock or claw grab retired `oldPid` into `newPid`: every craft
         * vantage and watch on it follows in memory, and networks.cfg keeps
         * the old id until SettleMerges, so a quickload to before the dock
         * finds the network on the original craft. Like a retarget it bumps
         * only Revision, so a form already open is not made stale. True when
         * anything changed. KSP announces each merge twice; the second finds
         * nothing to move.
         */
        public bool FollowMerge(uint oldPid, uint newPid)
        {
            if (oldPid == 0 || newPid == 0 || oldPid == newPid) return false;
            RecordMerge(oldPid, newPid);
            bool any = false;
            foreach (var n in _networks)
            {
                bool changed = n.WatchPersistentId == oldPid;
                if (changed)
                {
                    if (n.WatchUnsavedMergeOf == 0) n.WatchUnsavedMergeOf = oldPid;
                    n.WatchPersistentId = newPid;
                }
                for (int i = 0; i < n.Vantages.Count; i++)
                {
                    var sv = n.Vantages[i];
                    if (sv.Vantage.Kind != CommandVantageKind.Vessel || sv.Vantage.PersistentId != oldPid) continue;
                    n.Vantages[i] = new SavedVantage
                    {
                        Vantage = CommandVantage.Vessel(newPid),
                        Label = sv.Label,
                        Fallback = sv.Fallback,
                        UnsavedMergeOf = sv.UnsavedMergeOf != 0 ? sv.UnsavedMergeOf : oldPid,
                    };
                    changed = true;
                }
                if (!changed) continue;
                n.Revision++;
                any = true;
            }
            return any;
        }

        /* Kept flat so a chain of docks resolves in one step, and a craft that was absorbed and now survives cannot form a loop. */
        private void RecordMerge(uint oldPid, uint newPid)
        {
            _merges.Remove(newPid);
            foreach (var absorbed in new List<uint>(_merges.Keys))
            {
                var alias = _merges[absorbed];
                if (alias.Survivor != oldPid) continue;
                alias.Survivor = newPid;
                _merges[absorbed] = alias;
            }
            if (!_merges.ContainsKey(oldPid)) _merges[oldPid] = new MergeAlias { Survivor = newPid };
        }

        /* The craft `sent` is now, with `unsavedMergeOf` set to `sent` when the merge that retired it is not in a game save yet. */
        private uint ThroughMerges(uint sent, out uint unsavedMergeOf)
        {
            unsavedMergeOf = 0;
            if (!_merges.TryGetValue(sent, out var alias)) return sent;
            if (!alias.InSave) unsavedMergeOf = sent;
            return alias.Survivor;
        }

        private static uint PendingMergeOf(List<SavedVantage> vantages, uint live)
        {
            foreach (var sv in vantages)
                if (sv.UnsavedMergeOf != 0 && sv.Vantage.Kind == CommandVantageKind.Vessel && sv.Vantage.PersistentId == live)
                    return sv.UnsavedMergeOf;
            return 0;
        }

        /*
         * The game wrote a save holding the craft `inSave` names: merges it
         * records stop being pending, and the next write carries them. A
         * merge is in the save only if its survivor is there and the absorbed
         * craft is not, because KSP also writes the game it is loading, which
         * may predate the dock. True when a stored id is now settled.
         */
        public bool SettleMerges(Func<uint, bool> inSave)
        {
            bool Settled(uint absorbed, uint survivor) => inSave(survivor) && !inSave(absorbed);
            foreach (var absorbed in new List<uint>(_merges.Keys))
            {
                var alias = _merges[absorbed];
                if (alias.InSave || !Settled(absorbed, alias.Survivor)) continue;
                alias.InSave = true;
                _merges[absorbed] = alias;
            }
            bool any = false;
            foreach (var n in _networks)
            {
                if (n.WatchUnsavedMergeOf != 0 && Settled(n.WatchUnsavedMergeOf, n.WatchPersistentId))
                {
                    n.WatchUnsavedMergeOf = 0;
                    any = true;
                }
                foreach (var sv in n.Vantages)
                {
                    if (sv.UnsavedMergeOf == 0 || sv.Vantage.Kind != CommandVantageKind.Vessel || !Settled(sv.UnsavedMergeOf, sv.Vantage.PersistentId)) continue;
                    sv.UnsavedMergeOf = 0;
                    any = true;
                }
            }
            return any;
        }

        /* [code, text] when the request cannot be saved, else null. */
        internal static string[] Check(CommandCameraRequest r)
        {
            string name = r.Name?.Trim() ?? "";
            if (name.Length > MaxNameLength) return new[] { SavedNetworkCodes.BadName, $"a name takes at most {MaxNameLength} characters" };
            if (r.Vantages == null || (r.Vantages.Count == 0 && r.Rule == null))
                return new[] { SavedNetworkCodes.NoVantages, "a network needs at least one vantage or a rule" };
            if (r.Vantages.Count > NetworkMath.MaxVantages)
                return new[] { SavedNetworkCodes.TooManyVantages, $"a network takes at most {NetworkMath.MaxVantages} vantages" };
            for (int i = 0; i < r.Vantages.Count; i++)
            {
                var v = r.Vantages[i].Vantage;
                string why = v == null ? "no vantage" : v.Invalid();
                if (why != null) return new[] { SavedNetworkCodes.BadVantage, $"vantage {i}: {why}" };
            }
            if (r.Aim != null)
            {
                if (r.Aim.Kind != "vessel") return new[] { SavedNetworkCodes.BadAim, "a network watches a craft (a vessel aim)" };
                string why = r.Aim.Invalid();
                if (why != null) return new[] { SavedNetworkCodes.BadAim, why };
            }
            if (!AtLeastZeroOrUnset(r.MinHoldUt) || !AtLeastZeroOrUnset(r.MinHoldRealSeconds) || !AtLeastZeroOrUnset(r.MarginStops))
                return new[] { SavedNetworkCodes.BadNumber, "hold times and margin must be finite, 0 or more" };
            string badRule = r.Rule?.Invalid();
            if (badRule != null) return new[] { SavedNetworkCodes.BadRule, badRule };
            return null;
        }

        private static bool AtLeastZeroOrUnset(double v) => double.IsNaN(v) || (!double.IsInfinity(v) && v >= 0);

        private int FreeSlot()
        {
            var used = new HashSet<int>();
            foreach (var n in _networks) used.Add(n.Slot);
            used.UnionWith(_keptSlots);
            for (int k = 0; k < CameraId.NetworkSlots; k++)
            {
                int slot = (_nextSlot + k) % CameraId.NetworkSlots;
                if (!used.Contains(slot) && !(InUse != null && InUse(CameraId.NetworkWireId(slot)))) return slot;
            }
            return -1;
        }

        private static string CleanName(string name)
        {
            string s = Clean(name);
            return s.Length == 0 ? NetworkMath.DefaultName : s;
        }

        private static string CleanLabel(string label)
        {
            string s = Clean(label);
            if (s.Length == 0) return null;
            return s.Length > NetworkMath.MaxLabelLength ? s.Substring(0, NetworkMath.MaxLabelLength) : s;
        }

        /* One line, trimmed: the file keeps a value per line. */
        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (var c in s) sb.Append(char.IsControl(c) ? ' ' : c);
            return sb.ToString().Trim();
        }

        private static SavedNetwork Copy(SavedNetwork n)
        {
            var c = new SavedNetwork();
            CopyInto(n, c);
            return c;
        }

        private static void CopyInto(SavedNetwork from, SavedNetwork to)
        {
            to.NetworkId = from.NetworkId;
            to.Slot = from.Slot;
            to.Name = from.Name;
            to.WatchPersistentId = from.WatchPersistentId;
            to.WatchUnsavedMergeOf = from.WatchUnsavedMergeOf;
            to.Vantages = new List<SavedVantage>(from.Vantages);
            to.Rule = from.Rule;
            to.RuleMembers = new List<uint>(from.RuleMembers);
            to.RuleMembersOmitted = from.RuleMembersOmitted;
            to.MinHoldUt = from.MinHoldUt;
            to.MinHoldRealSeconds = from.MinHoldRealSeconds;
            to.MarginStops = from.MarginStops;
            to.Revision = from.Revision;
            to.ContentRevision = from.ContentRevision;
            to.CreateToken = from.CreateToken;
        }

        /*
         * networks.cfg: KSP's ConfigNode layout, one value per line, so a
         * player can read it. A network whose vantages no longer parse is
         * dropped with a reason in `skipped`; the rest load.
         */
        public string ToCfg()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("KERBCAST_NETWORKS\n{\n");
            sb.Append("\tnextSlot = ").Append(_nextSlot.ToString(inv)).Append('\n');
            foreach (var n in _networks)
            {
                sb.Append("\tNETWORK\n\t{\n");
                Line(sb, 2, "id", n.NetworkId);
                Line(sb, 2, "slot", n.Slot.ToString(inv));
                Line(sb, 2, "name", n.Name);
                Line(sb, 2, "revision", n.Revision.ToString(inv));
                Line(sb, 2, "contentRevision", n.ContentRevision.ToString(inv));
                if (n.CreateToken != null) Line(sb, 2, "createToken", n.CreateToken);
                Line(sb, 2, "watch", (n.WatchUnsavedMergeOf != 0 ? n.WatchUnsavedMergeOf : n.WatchPersistentId).ToString(inv));
                if (!double.IsNaN(n.MinHoldUt)) Line(sb, 2, "minHoldUt", n.MinHoldUt.ToString("R", inv));
                if (!double.IsNaN(n.MinHoldRealSeconds)) Line(sb, 2, "minHoldRealSeconds", n.MinHoldRealSeconds.ToString("R", inv));
                if (!double.IsNaN(n.MarginStops)) Line(sb, 2, "marginStops", n.MarginStops.ToString("R", inv));
                foreach (var sv in n.Vantages)
                {
                    var v = sv.Vantage;
                    sb.Append("\t\tVANTAGE\n\t\t{\n");
                    Line(sb, 3, "kind", KindTag(v.Kind));
                    switch (v.Kind)
                    {
                        case CommandVantageKind.LaunchSite:
                            if (v.Name.Length > 0) Line(sb, 3, "site", v.Name);
                            Line(sb, 3, "distance", v.Distance.ToString("R", inv));
                            Line(sb, 3, "bearing", v.Bearing.ToString("R", inv));
                            Line(sb, 3, "height", v.Height.ToString("R", inv));
                            break;
                        case CommandVantageKind.Station:
                            Line(sb, 3, "station", v.Name);
                            Line(sb, 3, "height", v.Height.ToString("R", inv));
                            break;
                        case CommandVantageKind.Surface:
                            Line(sb, 3, "body", v.Body);
                            Line(sb, 3, "latitude", v.Latitude.ToString("R", inv));
                            Line(sb, 3, "longitude", v.Longitude.ToString("R", inv));
                            Line(sb, 3, "height", v.Height.ToString("R", inv));
                            break;
                        default:
                            Line(sb, 3, "persistentId", (sv.UnsavedMergeOf != 0 ? sv.UnsavedMergeOf : v.PersistentId).ToString(inv));
                            break;
                    }
                    if (sv.Label != null) Line(sb, 3, "label", sv.Label);
                    if (sv.Fallback) Line(sb, 3, "fallback", "True");
                    sb.Append("\t\t}\n");
                }
                if (n.Rule != null)
                {
                    sb.Append("\t\tRULE\n\t\t{\n");
                    if (n.Rule.VesselTypes != null)
                        foreach (var t in n.Rule.VesselTypes) Line(sb, 3, "vesselType", t);
                    if (n.Rule.RelayAntenna.HasValue) Line(sb, 3, "relayAntenna", n.Rule.RelayAntenna.Value ? "True" : "False");
                    if (n.Rule.NameMatch != null) Line(sb, 3, "name" + char.ToUpperInvariant(n.Rule.NameMatch[0]) + n.Rule.NameMatch.Substring(1), n.Rule.NameText);
                    sb.Append("\t\t}\n");
                }
                sb.Append("\t}\n");
            }
            foreach (var node in _kept) node.Write(sb, 1);
            sb.Append("}\n");
            return sb.ToString();
        }

        private static void Line(StringBuilder sb, int depth, string key, string value)
        {
            sb.Append('\t', depth).Append(key).Append(" = ").Append(Clean(value)).Append('\n');
        }

        private static string KindTag(CommandVantageKind k)
        {
            switch (k)
            {
                case CommandVantageKind.LaunchSite: return "launchSite";
                case CommandVantageKind.Station: return "station";
                case CommandVantageKind.Surface: return "surface";
                default: return "vessel";
            }
        }

        /*
         * The set in networks.cfg text. False when the text is not a networks
         * file (no KERBCAST_NETWORKS node, or cut off part way), so the caller
         * never saves over it. A network this version cannot read is kept as
         * it was and written back, its slot and id still taken, with the
         * reason in `skipped`.
         */
        public static bool TryFromCfg(string text, List<string> skipped, out SavedNetworkSet set)
        {
            set = new SavedNetworkSet();
            if (string.IsNullOrWhiteSpace(text)) return true;
            var root = CfgNode.Parse(text, out bool balanced);
            var top = root.Child("KERBCAST_NETWORKS");
            if (top == null || !balanced) return false;
            var inv = CultureInfo.InvariantCulture;
            int.TryParse(top.Value("nextSlot"), NumberStyles.Integer, inv, out set._nextSlot);
            if (set._nextSlot < 0 || set._nextSlot >= CameraId.NetworkSlots) set._nextSlot = 0;
            var slots = new HashSet<int>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in top.ChildNodes)
            {
                if (node.Name != "NETWORK")
                {
                    skipped?.Add($"unknown node '{node.Name}'");
                    set._kept.Add(node);
                    continue;
                }
                string id = node.Value("id");
                bool slotRead = int.TryParse(node.Value("slot"), NumberStyles.Integer, inv, out int slot)
                    && slot >= 0 && slot < CameraId.NetworkSlots;
                string bad = null;
                if (!slotRead || id.Length == 0) bad = "no id or slot";
                else if (slots.Contains(slot) || ids.Contains(id)) bad = $"slot {slot} or its id is taken by an earlier one";
                var n = bad != null ? null : Network(node, id, slot, out bad);
                if (n == null)
                {
                    skipped?.Add($"network {id} '{node.Value("name")}': {bad}");
                    set._kept.Add(node);
                    if (slotRead && slots.Add(slot)) set._keptSlots.Add(slot);
                    if (id.Length > 0) ids.Add(id);
                    continue;
                }
                slots.Add(slot);
                ids.Add(id);
                set._networks.Add(n);
            }
            return true;
        }

        private static SavedNetwork Network(CfgNode node, string id, int slot, out string bad)
        {
            var inv = CultureInfo.InvariantCulture;
            bad = null;
            var n = new SavedNetwork
            {
                NetworkId = id,
                Slot = slot,
                Name = CleanName(node.Value("name")),
                MinHoldUt = Num(node, "minHoldUt"),
                MinHoldRealSeconds = Num(node, "minHoldRealSeconds"),
                MarginStops = Num(node, "marginStops"),
            };
            uint.TryParse(node.Value("revision"), NumberStyles.Integer, inv, out n.Revision);
            if (!uint.TryParse(node.Value("contentRevision"), NumberStyles.Integer, inv, out n.ContentRevision)) n.ContentRevision = n.Revision;
            string token = node.Value("createToken");
            n.CreateToken = token.Length > 0 ? token : null;
            uint.TryParse(node.Value("watch"), NumberStyles.Integer, inv, out n.WatchPersistentId);
            foreach (var vn in node.Children("VANTAGE"))
            {
                var v = VantageFrom(vn);
                string why = v == null ? $"unknown kind '{vn.Value("kind")}'" : v.Invalid();
                if (why != null)
                {
                    bad = why;
                    return null;
                }
                n.Vantages.Add(new SavedVantage
                {
                    Vantage = v,
                    Label = CleanLabel(vn.Value("label")),
                    Fallback = string.Equals(vn.Value("fallback"), "True", StringComparison.OrdinalIgnoreCase),
                });
            }
            var ruleNode = node.Child("RULE");
            if (ruleNode != null)
            {
                n.Rule = RuleFrom(ruleNode, out bad);
                if (n.Rule == null) return null;
            }
            /* A rule may stand alone: its network waits for craft to match. */
            if ((n.Vantages.Count == 0 && n.Rule == null) || n.Vantages.Count > NetworkMath.MaxVantages)
            {
                bad = $"{n.Vantages.Count} vantages";
                return null;
            }
            return n;
        }

        /* Null with `bad` set for a rule this version cannot read whole, which a newer one wrote: half of it would match craft it was never meant to. */
        private static NetworkRule RuleFrom(CfgNode node, out string bad)
        {
            bad = null;
            var rule = new NetworkRule();
            if (node.ChildNodes.Count > 0) bad = "a rule this version can not read";
            foreach (var kv in node.Values)
            {
                if (bad != null) break;
                switch (kv.Key)
                {
                    case "vesselType":
                        (rule.VesselTypes ?? (rule.VesselTypes = new List<string>())).Add(kv.Value);
                        break;
                    case "relayAntenna":
                        if (bool.TryParse(kv.Value, out bool relay)) rule.RelayAntenna = relay;
                        else bad = $"rule relayAntenna '{kv.Value}'";
                        break;
                    case "nameStartsWith":
                    case "nameContains":
                    case "nameEndsWith":
                        if (rule.NameMatch != null) bad = "a rule with two name terms";
                        rule.NameMatch = char.ToLowerInvariant(kv.Key[4]) + kv.Key.Substring(5);
                        rule.NameText = kv.Value;
                        break;
                    default:
                        bad = $"rule term '{kv.Key}' this version can not read";
                        break;
                }
            }
            if (bad == null) bad = rule.Invalid();
            return bad == null ? rule.Cleaned() : null;
        }

        private static CommandVantage VantageFrom(CfgNode n)
        {
            double Get(string key, double fallback)
            {
                double v = Num(n, key);
                return double.IsNaN(v) ? fallback : v;
            }
            switch (n.Value("kind"))
            {
                case "launchSite":
                    return CommandVantage.LaunchSite(n.Value("site"), Get("distance", CommandVantage.DefaultPadDistance),
                        Get("bearing", CommandVantage.DefaultPadBearing), Get("height", CommandVantage.DefaultPadHeight));
                case "station":
                    return CommandVantage.Station(n.Value("station"), Get("height", CommandVantage.DefaultStationHeight));
                case "surface":
                    return CommandVantage.Surface(n.Value("body"), Num(n, "latitude"), Num(n, "longitude"),
                        Get("height", CommandVantage.DefaultSurfaceHeight));
                case "vessel":
                    uint.TryParse(n.Value("persistentId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint pid);
                    return CommandVantage.Vessel(pid);
            }
            return null;
        }

        private static double Num(CfgNode n, string key) =>
            double.TryParse(n.Value(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN;

        /*
         * global.networks.json: the saved networks, then `hosts` (mods'
         * networks, always running), each with its camera when `running`
         * says it has one in this scene, and the latest outcomes.
         */
        public string Json(Func<uint, bool> running, IList<SavedNetwork> hosts, bool editable)
        {
            var sb = new StringBuilder(256 + _networks.Count * 512);
            sb.Append("{\"networks\":[");
            bool first = true;
            foreach (var n in _networks)
            {
                if (!first) sb.Append(',');
                first = false;
                AppendJson(sb, n, running(n.FlightId));
            }
            if (hosts != null)
                foreach (var n in hosts)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    AppendJson(sb, n, true);
                }
            sb.Append("],\"editable\":").Append(editable ? "true" : "false").Append(",\"results\":[");
            for (int i = 0; i < _outcomes.Count; i++)
            {
                var o = _outcomes[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"token\":").Append(Str(o.Token)).Append(",\"ok\":").Append(o.Ok ? "true" : "false");
                if (!string.IsNullOrEmpty(o.NetworkId)) sb.Append(",\"networkId\":").Append(Str(o.NetworkId));
                if (o.Code != null) sb.Append(",\"code\":").Append(Str(o.Code));
                if (o.Text != null) sb.Append(",\"text\":").Append(Str(o.Text));
                if (o.AtMs > 0) sb.Append(",\"atMs\":").Append(o.AtMs.ToString(CultureInfo.InvariantCulture));
                sb.Append('}');
            }
            sb.Append("]}\n");
            return sb.ToString();
        }

        private static void AppendJson(StringBuilder sb, SavedNetwork n, bool running)
        {
            var inv = CultureInfo.InvariantCulture;
            sb.Append("{\"networkId\":").Append(Str(n.NetworkId))
                .Append(",\"name\":").Append(Str(n.Name));
            if (n.WatchPersistentId != 0)
                sb.Append(",\"watch\":{\"kind\":\"vessel\",\"persistentId\":").Append(n.WatchPersistentId.ToString(inv)).Append('}');
            sb.Append(",\"vantages\":[");
            for (int i = 0; i < n.Vantages.Count; i++)
            {
                var sv = n.Vantages[i];
                var v = sv.Vantage;
                if (i > 0) sb.Append(',');
                sb.Append("{\"vantage\":{\"kind\":\"").Append(KindTag(v.Kind)).Append('"');
                switch (v.Kind)
                {
                    case CommandVantageKind.LaunchSite:
                        if (v.Name.Length > 0) sb.Append(",\"site\":").Append(Str(v.Name));
                        sb.Append(",\"distance\":").Append(Number(v.Distance)).Append(",\"bearing\":").Append(Number(v.Bearing))
                            .Append(",\"height\":").Append(Number(v.Height));
                        break;
                    case CommandVantageKind.Station:
                        sb.Append(",\"station\":").Append(Str(v.Name)).Append(",\"height\":").Append(Number(v.Height));
                        break;
                    case CommandVantageKind.Surface:
                        sb.Append(",\"body\":").Append(Str(v.Body)).Append(",\"latitude\":").Append(Number(v.Latitude))
                            .Append(",\"longitude\":").Append(Number(v.Longitude)).Append(",\"height\":").Append(Number(v.Height));
                        break;
                    default:
                        sb.Append(",\"persistentId\":").Append(v.PersistentId.ToString(inv));
                        break;
                }
                sb.Append('}');
                if (sv.Label != null) sb.Append(",\"label\":").Append(Str(sv.Label));
                sb.Append(",\"fallback\":").Append(sv.Fallback ? "true" : "false").Append('}');
            }
            sb.Append(']');
            if (n.Rule != null)
            {
                sb.Append(",\"rule\":{");
                bool term = false;
                if (n.Rule.VesselTypes != null)
                {
                    sb.Append("\"vesselTypes\":[");
                    for (int i = 0; i < n.Rule.VesselTypes.Count; i++) sb.Append(i > 0 ? "," : "").Append(Str(n.Rule.VesselTypes[i]));
                    sb.Append(']');
                    term = true;
                }
                if (n.Rule.RelayAntenna.HasValue)
                {
                    sb.Append(term ? "," : "").Append("\"relayAntenna\":").Append(n.Rule.RelayAntenna.Value ? "true" : "false");
                    term = true;
                }
                if (n.Rule.NameMatch != null)
                    sb.Append(term ? "," : "").Append("\"name\":{\"match\":").Append(Str(n.Rule.NameMatch)).Append(",\"text\":").Append(Str(n.Rule.NameText)).Append('}');
                sb.Append("},\"ruleMembers\":[");
                for (int i = 0; i < n.RuleMembers.Count; i++)
                    sb.Append(i > 0 ? "," : "").Append("{\"vantage\":{\"kind\":\"vessel\",\"persistentId\":")
                        .Append(n.RuleMembers[i].ToString(inv)).Append("},\"fallback\":false}");
                sb.Append(']');
                if (n.RuleMembersOmitted > 0) sb.Append(",\"ruleMembersOmitted\":").Append(n.RuleMembersOmitted.ToString(inv));
            }
            if (n.HasOptions)
            {
                sb.Append(",\"options\":{");
                bool first = true;
                void Opt(string key, double v)
                {
                    if (double.IsNaN(v)) return;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(key).Append("\":").Append(Number(v));
                }
                Opt("minHoldUt", n.MinHoldUt);
                Opt("minHoldRealSeconds", n.MinHoldRealSeconds);
                Opt("marginStops", n.MarginStops);
                sb.Append('}');
            }
            sb.Append(",\"revision\":").Append(n.Revision.ToString(inv));
            if (running) sb.Append(",\"flightId\":").Append(n.FlightId.ToString(inv));
            if (n.Owner != null) sb.Append(",\"owner\":").Append(Str(n.Owner));
            if (n.CreateToken != null) sb.Append(",\"createToken\":").Append(Str(n.CreateToken));
            sb.Append('}');
        }

        private static string Number(double v) =>
            double.IsNaN(v) || double.IsInfinity(v) ? "0" : v.ToString("R", CultureInfo.InvariantCulture);

        private static string Str(string s)
        {
            var sb = new StringBuilder((s?.Length ?? 0) + 2);
            sb.Append('"');
            foreach (var c in s ?? "")
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }

    /* Just enough of KSP's ConfigNode text for networks.cfg: named nodes in braces and "key = value" lines. */
    internal sealed class CfgNode
    {
        public readonly string Name;
        private readonly List<KeyValuePair<string, string>> _values = new List<KeyValuePair<string, string>>();
        private readonly List<CfgNode> _children = new List<CfgNode>();

        private CfgNode(string name) { Name = name; }

        /* The first value under `key`, or "". */
        public string Value(string key)
        {
            foreach (var kv in _values)
                if (kv.Key == key) return kv.Value;
            return "";
        }

        public CfgNode Child(string name)
        {
            foreach (var c in _children)
                if (c.Name == name) return c;
            return null;
        }

        public IEnumerable<CfgNode> Children(string name)
        {
            foreach (var c in _children)
                if (c.Name == name) yield return c;
        }

        public IReadOnlyList<CfgNode> ChildNodes => _children;

        public IReadOnlyList<KeyValuePair<string, string>> Values => _values;

        /* The node as it was read, values first, for a network kept unread. */
        public void Write(StringBuilder sb, int depth)
        {
            sb.Append('\t', depth).Append(Name).Append('\n');
            sb.Append('\t', depth).Append("{\n");
            foreach (var kv in _values) sb.Append('\t', depth + 1).Append(kv.Key).Append(" = ").Append(kv.Value).Append('\n');
            foreach (var c in _children) c.Write(sb, depth + 1);
            sb.Append('\t', depth).Append("}\n");
        }

        /* `balanced` is false when a brace is left open (a file cut off) or a "}" has nothing to close. */
        public static CfgNode Parse(string text, out bool balanced)
        {
            balanced = true;
            var root = new CfgNode("");
            var stack = new Stack<CfgNode>();
            stack.Push(root);
            string pendingName = null;
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line == "{")
                {
                    var node = new CfgNode(pendingName ?? "");
                    stack.Peek()._children.Add(node);
                    stack.Push(node);
                    pendingName = null;
                    continue;
                }
                if (line == "}")
                {
                    pendingName = null;
                    if (stack.Count > 1) stack.Pop();
                    else balanced = false;
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq < 0)
                {
                    string name = line.EndsWith("{") ? line.Substring(0, line.Length - 1).Trim() : line;
                    if (line.EndsWith("{"))
                    {
                        var node = new CfgNode(name);
                        stack.Peek()._children.Add(node);
                        stack.Push(node);
                        pendingName = null;
                    }
                    else pendingName = name;
                    continue;
                }
                pendingName = null;
                stack.Peek()._values.Add(new KeyValuePair<string, string>(line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim()));
            }
            if (stack.Count != 1) balanced = false;
            return root;
        }
    }

    /*
     * The save and delete tokens seen this game session and each one's last
     * answer. A request carried into the next scene is not applied twice, and
     * a client retrying a token still hears back, even from an earlier scene.
     */
    internal sealed class SavedNetworkTokens
    {
        private readonly int _kept;
        private readonly Queue<string> _order = new Queue<string>();
        private readonly Dictionary<string, SavedNetworkOutcome> _seen = new Dictionary<string, SavedNetworkOutcome>(StringComparer.Ordinal);

        public SavedNetworkTokens(int kept) { _kept = kept; }

        /* False when the token was claimed before. An empty token is never remembered. */
        public bool Claim(string token)
        {
            if (string.IsNullOrEmpty(token)) return true;
            if (_seen.ContainsKey(token)) return false;
            _seen[token] = default;
            _order.Enqueue(token);
            while (_order.Count > _kept) _seen.Remove(_order.Dequeue());
            return true;
        }

        public void Remember(SavedNetworkOutcome outcome)
        {
            if (!string.IsNullOrEmpty(outcome.Token) && _seen.ContainsKey(outcome.Token)) _seen[outcome.Token] = outcome;
        }

        public bool TryLast(string token, out SavedNetworkOutcome outcome)
        {
            outcome = default;
            return !string.IsNullOrEmpty(token) && _seen.TryGetValue(token, out outcome) && outcome.Token != null;
        }
    }

    /*
     * When global.networks.json is rewritten: only when its text changes or
     * a change asks for it, and never after Stop, whose read-only listing
     * must stand until the next scene writes its own.
     */
    internal sealed class SavedNetworkPublisher
    {
        private readonly Func<string, bool> _write;
        private string _written;

        public bool Stopped { get; private set; }

        public SavedNetworkPublisher(Func<string, bool> write) { _write = write; }

        public void Publish(string json, bool force)
        {
            if (Stopped || (!force && json == _written)) return;
            if (_write(json)) _written = json;
        }

        public void Stop(string json)
        {
            if (Stopped) return;
            Stopped = true;
            if (_write(json)) _written = json;
        }
    }

    /*
     * networks.cfg on disk. A save writes a flushed .tmp and swaps it in,
     * keeping the last file as .bak, so a crash at any point leaves a whole
     * file to load. Unity-free, so each case is tested without the game.
     */
    internal static class SavedNetworkFile
    {
        public enum LoadResult
        {
            /* Read, or no file yet: saves may go ahead. */
            Ok,
            /* The file is there but is not a networks file: saving would lose it. */
            Unreadable,
        }

        /*
         * The set at `path`. A missing or empty file is recovered from its
         * .tmp (a save cut off before the swap) or its .bak, noted in `log`.
         */
        public static LoadResult Load(string path, List<string> log, out SavedNetworkSet set)
        {
            set = new SavedNetworkSet();
            string text = ReadOrNull(path);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var skipped = new List<string>();
                if (!SavedNetworkSet.TryFromCfg(text, skipped, out set))
                {
                    set = new SavedNetworkSet();
                    log?.Add($"{path} is not a networks file; saved networks are read only until it is fixed or removed");
                    return LoadResult.Unreadable;
                }
                foreach (var why in skipped) log?.Add($"{path}: {why}; kept as written");
                return LoadResult.Ok;
            }
            foreach (var spare in new[] { path + ".tmp", path + ".bak" })
            {
                string spareText = ReadOrNull(spare);
                if (string.IsNullOrWhiteSpace(spareText)) continue;
                var skipped = new List<string>();
                if (!SavedNetworkSet.TryFromCfg(spareText, skipped, out var recovered)) continue;
                set = recovered;
                log?.Add($"{path} was {(text == null ? "missing" : "empty")}; recovered {set.Networks.Count} network(s) from {System.IO.Path.GetFileName(spare)}");
                return LoadResult.Ok;
            }
            return LoadResult.Ok;
        }

        public static void Save(string path, string text)
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            using (var fs = new System.IO.FileStream(tmp, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None))
            {
                var bytes = new UTF8Encoding(false).GetBytes(text);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 0)
                System.IO.File.Replace(tmp, path, path + ".bak");
            else
            {
                if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                System.IO.File.Move(tmp, path);
            }
        }

        /* Null only for a file that is not there. Any other read error reaches the caller: taking it for a missing file would recover an older spare and later save over the real one. */
        private static string ReadOrNull(string path)
        {
            try { return System.IO.File.ReadAllText(path); }
            catch (System.IO.FileNotFoundException) { return null; }
            catch (System.IO.DirectoryNotFoundException) { return null; }
        }
    }
}
