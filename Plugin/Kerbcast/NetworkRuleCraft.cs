using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * Every craft the game knows, loaded or not, as a NetworkRule reads it.
     * Whether a craft can relay comes from its parts' prefabs, since KSP
     * does not save an antenna's type with the craft, and is kept per craft
     * until its part count changes.
     */
    internal sealed class NetworkRuleCraft
    {
        private struct RelayRead
        {
            public int Parts;
            public bool Relay;
        }

        private readonly Dictionary<uint, RelayRead> _relay = new Dictionary<uint, RelayRead>();
        private readonly HashSet<uint> _seen = new HashSet<uint>();
        private readonly List<uint> _gone = new List<uint>();
        /* Each VesselType's name, so a sweep does not build one string per craft. */
        private readonly Dictionary<int, string> _typeNames = new Dictionary<int, string>();

        public void Gather(List<RuleCraft> into)
        {
            into.Clear();
            _seen.Clear();
            var vessels = FlightGlobals.fetch != null ? FlightGlobals.Vessels : null;
            if (vessels != null)
                foreach (var v in vessels)
                {
                    if (v == null || v.state == Vessel.State.DEAD || v.persistentId == 0 || !_seen.Add(v.persistentId)) continue;
                    into.Add(new RuleCraft { PersistentId = v.persistentId, VesselType = TypeName(v.vesselType), RelayAntenna = Relay(v), Name = Shown(v.vesselName) });
                }
            var protos = HighLogic.CurrentGame?.flightState?.protoVessels;
            if (protos != null)
                foreach (var pv in protos)
                {
                    if (pv == null || pv.persistentId == 0 || !SubjectTrack.RecordCounts(pv) || !_seen.Add(pv.persistentId)) continue;
                    into.Add(new RuleCraft { PersistentId = pv.persistentId, VesselType = TypeName(pv.vesselType), RelayAntenna = Relay(pv), Name = Shown(pv.vesselName) });
                }
            if (_relay.Count > _seen.Count * 2 + 16)
            {
                _gone.Clear();
                foreach (var pid in _relay.Keys)
                    if (!_seen.Contains(pid)) _gone.Add(pid);
                foreach (var pid in _gone) _relay.Remove(pid);
            }
        }

        /* The name as the game shows it: only a stock name key needs the localizer, which builds a new string each call. */
        internal static string Shown(string vesselName) =>
            vesselName != null && vesselName.StartsWith("#", StringComparison.Ordinal) ? KSP.Localization.Localizer.Format(vesselName) : vesselName ?? "";

        private string TypeName(VesselType t)
        {
            if (!_typeNames.TryGetValue((int)t, out var name)) _typeNames[(int)t] = name = t.ToString();
            return name;
        }

        /* Whether the craft has an antenna that can relay, as a rule reads it. */
        public bool Relay(Vessel v)
        {
            if (!v.loaded && v.protoVessel != null) return Relay(v.protoVessel);
            int parts = v.parts?.Count ?? 0;
            if (_relay.TryGetValue(v.persistentId, out var read) && read.Parts == parts) return read.Relay;
            bool relay = false;
            if (v.parts != null)
                foreach (var p in v.parts)
                    if (p != null && HasRelay(p)) { relay = true; break; }
            _relay[v.persistentId] = new RelayRead { Parts = parts, Relay = relay };
            return relay;
        }

        private bool Relay(ProtoVessel pv)
        {
            int parts = pv.protoPartSnapshots?.Count ?? 0;
            if (_relay.TryGetValue(pv.persistentId, out var read) && read.Parts == parts) return read.Relay;
            bool relay = false;
            if (pv.protoPartSnapshots != null)
                foreach (var pps in pv.protoPartSnapshots)
                {
                    var prefab = pps?.partInfo?.partPrefab;
                    if (prefab != null && HasRelay(prefab)) { relay = true; break; }
                }
            _relay[pv.persistentId] = new RelayRead { Parts = parts, Relay = relay };
            return relay;
        }

        private static bool HasRelay(Part p)
        {
            try
            {
                foreach (var m in p.FindModulesImplementing<ModuleDataTransmitter>())
                    if (m != null && m.antennaType == AntennaType.RELAY) return true;
            }
            catch (Exception)
            {
                /* A part a mod left half built reads as no relay rather than stopping the scan. */
            }
            return false;
        }
    }
}
