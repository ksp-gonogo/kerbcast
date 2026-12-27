using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Kerbcast
{
    internal enum CommandRequestOp
    {
        Create,
        Destroy,
        Aim,
        SaveNetwork,
        DeleteNetwork,
    }

    /* A command camera aim as a client sent it, before KerbcastControl.AimOf
       turns it into a CommandAim. Kind is the wire's CommandAimKind tag;
       absent numbers are NaN so validation can tell them from zero. */
    internal sealed class CommandAimSpec
    {
        public string Kind = "";
        public uint PersistentId;
        public string Body = "";
        public double Inclination = double.NaN, Eccentricity = double.NaN, SemiMajorAxis = double.NaN,
            Lan = double.NaN, ArgumentOfPeriapsis = double.NaN, MeanAnomalyAtEpoch = double.NaN, Epoch = double.NaN;
        public double Latitude = double.NaN, Longitude = double.NaN, Altitude;
        public double Ut = double.NaN;
        public double[] Position, Velocity;
        public double Azimuth = double.NaN, Elevation = double.NaN;
        public uint SubjectPersistentId;
        public double FramingMarginM;
        /* A vessel aim at a craft too uncertain to frame, accepted on purpose: a search. */
        public bool AllowUncertain;

        public string Invalid()
        {
            if (!Finite(FramingMarginM) || FramingMarginM < 0) return "framingMarginM must be a finite number, 0 or more";
            switch (Kind)
            {
                case "vessel":
                    return PersistentId == 0 ? "a vessel aim needs a persistentId" : null;
                case "orbit":
                    if (Body.Length == 0) return "an orbit aim needs a body name";
                    return Finite(Inclination) && Finite(Eccentricity) && Finite(SemiMajorAxis) && Finite(Lan)
                        && Finite(ArgumentOfPeriapsis) && Finite(MeanAnomalyAtEpoch) && Finite(Epoch)
                        ? null : "an orbit aim needs every element, finite";
                case "surface":
                    if (Body.Length == 0) return "a surface aim needs a body name";
                    if (!Finite(Latitude) || Latitude < -90 || Latitude > 90) return "latitude must be within -90..90";
                    return Finite(Longitude) && Finite(Altitude) ? null : "longitude and altitude must be finite";
                case "positionAt":
                    if (Body.Length == 0) return "a positionAt aim needs a body name";
                    return Finite(Ut) && Vec3(Position) && Vec3(Velocity)
                        ? null : "a positionAt aim needs a finite ut, position and velocity";
                case "direction":
                    if (!Finite(Azimuth)) return "a direction aim needs a finite azimuth";
                    return Finite(Elevation) && Elevation >= -90 && Elevation <= 90
                        ? null : "elevation must be within -90..90";
            }
            return $"unknown aim kind '{Kind}'";
        }

        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static bool Vec3(double[] v) => v != null && v.Length == 3 && Finite(v[0]) && Finite(v[1]) && Finite(v[2]);
    }

    /* One vantage of a saved network, as a client sent it and the save keeps it. */
    internal sealed class SavedVantage
    {
        public CommandVantage Vantage;
        /* Null keeps the site's own name. */
        public string Label;
        public bool Fallback;
        /* The craft networks.cfg keeps for this vantage until the game saves the merge that moved it; 0 with none pending. */
        public uint UnsavedMergeOf;
    }

    /*
     * Which craft a saved network takes in beside its named vantages, each
     * as a craft vantage for as long as it exists and matches. Every term
     * given must match; a null term asks nothing, and a rule must give one.
     * Debris is left out unless VesselTypes names it.
     */
    internal sealed class NetworkRule
    {
        public const int MaxVesselTypes = 32;
        public const int MaxNameLength = 64;
        public const string StartsWith = "startsWith", Contains = "contains", EndsWith = "endsWith";

        /* KSP's VesselType names, as a rule spells them. */
        public static readonly string[] KnownVesselTypes =
        {
            "Debris", "SpaceObject", "Unknown", "Probe", "Relay", "Rover", "Lander", "Ship", "Plane", "Station", "Base",
            "EVA", "Flag", "DeployedScienceController", "DeployedSciencePart", "DroppedPart", "DeployedGroundPart",
        };

        /* Any of these vessel types. */
        public List<string> VesselTypes;
        /* True for craft with an antenna that can relay, false for craft with none. */
        public bool? RelayAntenna;
        /* With NameText, how the craft's name must hold the text: StartsWith, Contains or EndsWith. Null asks nothing of the name. */
        public string NameMatch;
        /* Literal text, compared without regard to case. */
        public string NameText;

        public bool HasTerms => VesselTypes != null || RelayAntenna.HasValue || NameMatch != null;

        /* Null when the rule can be saved, else why not. */
        public string Invalid()
        {
            if (!HasTerms) return "a rule needs at least one term";
            if (NameMatch != null)
            {
                if (NameMatch != StartsWith && NameMatch != Contains && NameMatch != EndsWith)
                    return $"name match '{NameMatch}' is not startsWith, contains or endsWith";
                string text = NameText?.Trim() ?? "";
                if (text.Length == 0) return "name needs some text to match";
                if (text.Length > MaxNameLength) return $"name text takes at most {MaxNameLength} characters";
                foreach (var c in text)
                    if (char.IsControl(c)) return "name text must be one line";
            }
            if (VesselTypes == null) return null;
            if (VesselTypes.Count == 0) return "vesselTypes needs at least one type";
            if (VesselTypes.Count > MaxVesselTypes) return $"vesselTypes takes at most {MaxVesselTypes} types";
            foreach (var t in VesselTypes)
                if (Canonical(t) == null) return $"unknown vessel type '{t}'";
            return null;
        }

        /* The type as KnownVesselTypes spells it, matched without case; null for none. */
        public static string Canonical(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var k in KnownVesselTypes)
                if (string.Equals(k, name.Trim(), StringComparison.OrdinalIgnoreCase)) return k;
            return null;
        }

        public bool Matches(string vesselType, bool hasRelayAntenna, string craftName)
        {
            /* Debris is taken only when asked for by type, so a name or antenna term never gathers spent stages. */
            if (VesselTypes == null ? vesselType == "Debris" : !VesselTypes.Contains(vesselType)) return false;
            if (RelayAntenna.HasValue && RelayAntenna.Value != hasRelayAntenna) return false;
            return NameMatch == null || NameFits(craftName ?? "");
        }

        public bool NameFits(string craftName)
        {
            switch (NameMatch)
            {
                case StartsWith: return craftName.StartsWith(NameText, StringComparison.OrdinalIgnoreCase);
                case EndsWith: return craftName.EndsWith(NameText, StringComparison.OrdinalIgnoreCase);
                case Contains: return craftName.IndexOf(NameText, StringComparison.OrdinalIgnoreCase) >= 0;
                default: return true;
            }
        }

        /* A copy with each type spelled as KnownVesselTypes does, repeats dropped and the name text trimmed; call once Invalid() is null. */
        public NetworkRule Cleaned()
        {
            var c = new NetworkRule { RelayAntenna = RelayAntenna, NameMatch = NameMatch, NameText = NameMatch != null ? NameText.Trim() : null };
            if (VesselTypes == null) return c;
            c.VesselTypes = new List<string>(VesselTypes.Count);
            foreach (var t in VesselTypes)
            {
                string k = Canonical(t);
                if (k != null && !c.VesselTypes.Contains(k)) c.VesselTypes.Add(k);
            }
            return c;
        }

        public static bool Same(NetworkRule a, NetworkRule b)
        {
            if (a == null || b == null) return a == b;
            if (a.RelayAntenna != b.RelayAntenna || a.NameMatch != b.NameMatch || a.NameText != b.NameText || (a.VesselTypes == null) != (b.VesselTypes == null)) return false;
            if (a.VesselTypes == null) return true;
            if (a.VesselTypes.Count != b.VesselTypes.Count) return false;
            foreach (var t in a.VesselTypes)
                if (!b.VesselTypes.Contains(t)) return false;
            return true;
        }
    }

    /* The codes a NetworkResult carries. */
    internal static class SavedNetworkCodes
    {
        public const string NotOwner = "notOwner";
        public const string NotFound = "notFound";
        public const string Stale = "stale";
        public const string NoVantages = "noVantages";
        public const string TooManyVantages = "tooManyVantages";
        public const string BadVantage = "badVantage";
        public const string BadAim = "badAim";
        public const string BadName = "badName";
        public const string BadNumber = "badNumber";
        public const string BadRule = "badRule";
        public const string Full = "full";
        public const string NotRunning = "notRunning";
        public const string WriteFailed = "writeFailed";
    }

    /* One entry of global.commands.json, which the sidecar appends to for
       every create-command-camera, destroy-command-camera, set-command-aim,
       save-network and delete-network a client sends. */
    internal sealed class CommandCameraRequest
    {
        public ulong Id;
        public CommandRequestOp Op;
        /* Create: the client's token, echoed in the new camera's manifest. */
        public string Token = "";
        public string Name = "";
        public CommandVantage Vantage;
        /* Create and Aim; null on Aim returns the camera to its default. */
        public CommandAimSpec Aim;
        /* Destroy and Aim. */
        public uint FlightId;

        /* SaveNetwork and DeleteNetwork: the network named (empty to create
           one), the revision the client edited (-1 when it sent none), the
           vantages and options. Token and Name serve them too, and Aim holds
           the watch. A request too malformed to apply keeps its token with
           Refusal set, so the client still hears why. */
        public string NetworkId = "";
        public long BaseRevision = -1;
        public List<SavedVantage> Vantages;
        /* Null for a network of named vantages only. */
        public NetworkRule Rule;
        /* The request named `rule`, null included; an edit without it keeps the stored rule. */
        public bool RuleGiven;
        public double MinHoldUt = double.NaN, MinHoldRealSeconds = double.NaN, MarginStops = double.NaN;
        public string RefusalCode;
        public string RefusalText;
        /* Unix milliseconds when the sidecar queued it; NaN from a sidecar that does not say. */
        public double QueuedAtMs = double.NaN;

        public bool IsNetworkOp => Op == CommandRequestOp.SaveNetwork || Op == CommandRequestOp.DeleteNetwork;

        /* The requests in `json`, malformed entries skipped with a reason in
           `skipped`. An unreadable file yields an empty list. */
        public static List<CommandCameraRequest> ParseFile(string json, List<string> skipped)
        {
            var result = new List<CommandCameraRequest>();
            object root;
            try { root = MiniJson.Parse(json); }
            catch (FormatException ex)
            {
                skipped?.Add("unreadable: " + ex.Message);
                return result;
            }
            if (!(root is Dictionary<string, object> obj) || !(obj.TryGetValue("requests", out var reqs))
                || !(reqs is List<object> list))
                return result;
            foreach (var item in list)
            {
                var req = FromJson(item as Dictionary<string, object>, out string why);
                if (req != null) result.Add(req);
                else skipped?.Add(why);
            }
            return result;
        }

        private static CommandCameraRequest FromJson(Dictionary<string, object> o, out string why)
        {
            why = null;
            if (o == null) { why = "not an object"; return null; }
            double idNum = Num(o, "id", -1);
            if (idNum < 1 || idNum != Math.Floor(idNum)) { why = "missing id"; return null; }
            var req = new CommandCameraRequest { Id = (ulong)idNum, QueuedAtMs = Num(o, "queuedAtMs", double.NaN) };
            string op = Str(o, "op");
            switch (op)
            {
                case "create":
                    req.Op = CommandRequestOp.Create;
                    req.Token = Str(o, "token");
                    req.Name = Str(o, "name");
                    req.Vantage = VantageFrom(Obj(o, "vantage"), out why);
                    if (req.Vantage == null) { why = $"request {req.Id}: {why}"; return null; }
                    req.Aim = AimFrom(Obj(o, "aim"));
                    return req;
                case "destroy":
                    req.Op = CommandRequestOp.Destroy;
                    req.FlightId = U32(o, "flightId");
                    return req;
                case "aim":
                    req.Op = CommandRequestOp.Aim;
                    req.Token = Str(o, "token");
                    req.FlightId = U32(o, "flightId");
                    req.Aim = AimFrom(Obj(o, "aim"));
                    return req;
                case "saveNetwork":
                    req.Op = CommandRequestOp.SaveNetwork;
                    req.Token = Str(o, "token");
                    req.NetworkId = Str(o, "networkId");
                    double rev = Num(o, "baseRevision", -1);
                    req.BaseRevision = rev >= 0 && rev <= uint.MaxValue && rev == Math.Floor(rev) ? (long)rev : -1;
                    req.Name = Str(o, "name");
                    req.Aim = AimFrom(Obj(o, "watch"));
                    var options = Obj(o, "options");
                    if (options != null)
                    {
                        req.MinHoldUt = Num(options, "minHoldUt", double.NaN);
                        req.MinHoldRealSeconds = Num(options, "minHoldRealSeconds", double.NaN);
                        req.MarginStops = Num(options, "marginStops", double.NaN);
                    }
                    req.Vantages = new List<SavedVantage>();
                    if (o.TryGetValue("vantages", out var vs) && vs is List<object> vlist)
                    {
                        for (int i = 0; i < vlist.Count; i++)
                        {
                            var item = vlist[i] as Dictionary<string, object>;
                            var vantage = VantageFrom(item != null ? Obj(item, "vantage") : null, out string bad);
                            if (vantage == null)
                            {
                                req.RefusalCode = SavedNetworkCodes.BadVantage;
                                req.RefusalText = $"vantage {i}: {bad}";
                                break;
                            }
                            string label = Str(item, "label");
                            req.Vantages.Add(new SavedVantage
                            {
                                Vantage = vantage,
                                Label = label.Length > 0 ? label : null,
                                Fallback = Bool(item, "fallback"),
                            });
                        }
                    }
                    if (o.TryGetValue("rule", out var ruleValue))
                    {
                        req.RuleGiven = true;
                        string badRule = null;
                        if (ruleValue is Dictionary<string, object> rule) req.Rule = RuleFrom(rule, out badRule);
                        else if (ruleValue != null) badRule = "rule must be an object or null";
                        if (badRule != null && req.RefusalCode == null)
                        {
                            req.RefusalCode = SavedNetworkCodes.BadRule;
                            req.RefusalText = badRule;
                        }
                    }
                    return req;
                case "deleteNetwork":
                    req.Op = CommandRequestOp.DeleteNetwork;
                    req.Token = Str(o, "token");
                    req.NetworkId = Str(o, "networkId");
                    return req;
            }
            why = $"request {req.Id}: unknown op '{op}'";
            return null;
        }

        private static CommandVantage VantageFrom(Dictionary<string, object> v, out string why)
        {
            why = null;
            if (v == null) { why = "no vantage"; return null; }
            switch (Str(v, "kind"))
            {
                case "launchSite":
                    return CommandVantage.LaunchSite(Str(v, "site"),
                        Num(v, "distance", CommandVantage.DefaultPadDistance),
                        Num(v, "bearing", CommandVantage.DefaultPadBearing),
                        Num(v, "height", CommandVantage.DefaultPadHeight));
                case "station":
                    return CommandVantage.Station(Str(v, "station"), Num(v, "height", CommandVantage.DefaultStationHeight));
                case "surface":
                    return CommandVantage.Surface(Str(v, "body"), Num(v, "latitude", double.NaN),
                        Num(v, "longitude", double.NaN), Num(v, "height", CommandVantage.DefaultSurfaceHeight));
                case "vessel":
                    return CommandVantage.Vessel(U32(v, "persistentId"));
            }
            why = $"unknown vantage kind '{Str(v, "kind")}'";
            return null;
        }

        private static CommandAimSpec AimFrom(Dictionary<string, object> a)
        {
            if (a == null) return null;
            return new CommandAimSpec
            {
                Kind = Str(a, "kind"),
                PersistentId = U32(a, "persistentId"),
                Body = Str(a, "body"),
                Inclination = Num(a, "inclination", double.NaN),
                Eccentricity = Num(a, "eccentricity", double.NaN),
                SemiMajorAxis = Num(a, "semiMajorAxis", double.NaN),
                Lan = Num(a, "lan", double.NaN),
                ArgumentOfPeriapsis = Num(a, "argumentOfPeriapsis", double.NaN),
                MeanAnomalyAtEpoch = Num(a, "meanAnomalyAtEpoch", double.NaN),
                Epoch = Num(a, "epoch", double.NaN),
                Latitude = Num(a, "latitude", double.NaN),
                Longitude = Num(a, "longitude", double.NaN),
                Altitude = Num(a, "altitude", 0),
                Ut = Num(a, "ut", double.NaN),
                Position = Vec(a, "position"),
                Velocity = Vec(a, "velocity"),
                Azimuth = Num(a, "azimuth", double.NaN),
                Elevation = Num(a, "elevation", double.NaN),
                SubjectPersistentId = U32(a, "subjectPersistentId"),
                FramingMarginM = Num(a, "framingMarginM", 0),
                AllowUncertain = Bool(a, "allowUncertain"),
            };
        }

        /* Null with `why` set for a term this version does not know or one of the wrong type: guessing would match more craft than asked. */
        private static NetworkRule RuleFrom(Dictionary<string, object> r, out string why)
        {
            why = null;
            var rule = new NetworkRule();
            foreach (var kv in r)
            {
                switch (kv.Key)
                {
                    case "vesselTypes":
                        if (kv.Value == null) break;
                        if (!(kv.Value is List<object> list)) { why = "vesselTypes must be a list of vessel type names"; return null; }
                        rule.VesselTypes = new List<string>(list.Count);
                        foreach (var t in list)
                        {
                            if (!(t is string s)) { why = "vesselTypes must be a list of vessel type names"; return null; }
                            rule.VesselTypes.Add(s);
                        }
                        break;
                    case "relayAntenna":
                        if (kv.Value == null) break;
                        if (!(kv.Value is bool b)) { why = "relayAntenna must be true or false"; return null; }
                        rule.RelayAntenna = b;
                        break;
                    case "name":
                        if (kv.Value == null) break;
                        if (!(kv.Value is Dictionary<string, object> name)) { why = "name must be an object with match and text"; return null; }
                        foreach (var nk in name)
                        {
                            if (nk.Key == "match" && nk.Value is string m) rule.NameMatch = m;
                            else if (nk.Key == "text" && nk.Value is string t) rule.NameText = t;
                            else { why = $"name.{nk.Key} is not known or not text"; return null; }
                        }
                        if (rule.NameMatch == null) { why = "name needs a match: startsWith, contains or endsWith"; return null; }
                        break;
                    default:
                        why = $"rule term '{kv.Key}' is not known";
                        return null;
                }
            }
            return rule;
        }

        /* A numeric array; null when absent or holding anything else. */
        private static double[] Vec(Dictionary<string, object> o, string key)
        {
            if (!o.TryGetValue(key, out var v) || !(v is List<object> list)) return null;
            var result = new double[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                if (!(list[i] is double d)) return null;
                result[i] = d;
            }
            return result;
        }

        private static Dictionary<string, object> Obj(Dictionary<string, object> o, string key) =>
            o.TryGetValue(key, out var v) ? v as Dictionary<string, object> : null;

        private static string Str(Dictionary<string, object> o, string key) =>
            o.TryGetValue(key, out var v) && v is string s ? s : "";

        private static bool Bool(Dictionary<string, object> o, string key) =>
            o.TryGetValue(key, out var v) && v is bool b && b;

        private static double Num(Dictionary<string, object> o, string key, double fallback) =>
            o.TryGetValue(key, out var v) && v is double d ? d : fallback;

        private static uint U32(Dictionary<string, object> o, string key)
        {
            double d = Num(o, key, 0);
            return d >= 0 && d <= uint.MaxValue && d == Math.Floor(d) ? (uint)d : 0u;
        }
    }

    /* Which requests in global.commands.json are new. Ids only grow, so a
       request at or below the last applied id is a replay of the same file
       and is skipped; the file is re-read whole on every change. A create's
       token is claimed once per scene, so a client retrying with the same
       token, or a create replayed after its camera was destroyed, never
       makes a second camera. */
    internal sealed class CommandRequestLedger
    {
        private readonly HashSet<string> _tokens = new HashSet<string>(StringComparer.Ordinal);

        public ulong LastAppliedId { get; private set; }

        /* A new scene starts past every request already in the file: those
           were for the scene before. */
        public void SeedFrom(List<CommandCameraRequest> existing)
        {
            foreach (var r in existing)
                if (r.Id > LastAppliedId) LastAppliedId = r.Id;
        }

        /* How long before a scene starts a network save or delete is still applied in it. */
        public const double CarryOverMs = 60000;

        /*
         * The network saves and deletes in a file a new scene seeds from that
         * were queued in the last CarryOverMs: sent while the game was loading
         * or in a scene that could not apply them, they are applied now rather
         * than lost. Their tokens keep a repeat from applying twice.
         */
        public static List<CommandCameraRequest> CarriedOver(List<CommandCameraRequest> existing, double nowMs)
        {
            var carried = new List<CommandCameraRequest>();
            foreach (var r in existing)
                if (r.IsNetworkOp && !double.IsNaN(r.QueuedAtMs) && nowMs - r.QueuedAtMs <= CarryOverMs && r.QueuedAtMs <= nowMs + 5000)
                    carried.Add(r);
            carried.Sort((a, b) => a.Id.CompareTo(b.Id));
            return carried;
        }

        public List<CommandCameraRequest> Fresh(List<CommandCameraRequest> requests)
        {
            var fresh = new List<CommandCameraRequest>();
            foreach (var r in requests)
                if (r.Id > LastAppliedId) fresh.Add(r);
            fresh.Sort((a, b) => a.Id.CompareTo(b.Id));
            if (fresh.Count > 0) LastAppliedId = fresh[fresh.Count - 1].Id;
            return fresh;
        }

        /* False when the token was already used this scene. An empty token
           is never deduplicated. */
        public bool ClaimToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return true;
            return _tokens.Add(token);
        }
    }

    /* When to re-read the request file. Every frame the sidecar's change
       count (see ChangeSignal) is compared with the last one seen, and a move
       is read on that frame, so an aim a client streams at 10 a second lands
       the frame after it arrives. The file is also read every SafetySeconds
       whatever the count says, which covers a sidecar too old to keep the
       count, a signal not yet opened, and a signal file replaced under its
       mapping. The file's write time cannot stand in for the count: Mono on
       Linux reports it to the whole second. */
    internal sealed class CommandFilePoll
    {
        public const float SafetySeconds = 0.25f;

        private long _lastCount = long.MinValue;
        private float _sinceRead = float.PositiveInfinity;
        private bool _lastBySignal;
        private bool _retryPending, _lastWasRetry;

        /* `count` is the signal's value, or any fixed number while there is no signal. */
        public bool Due(float deltaSeconds, long count)
        {
            _sinceRead += deltaSeconds;
            bool moved = count != _lastCount;
            if (!moved && !_retryPending && _sinceRead < SafetySeconds) return false;
            _lastCount = count;
            _sinceRead = 0f;
            _lastBySignal = moved || _retryPending;
            _lastWasRetry = _retryPending;
            _retryPending = false;
            return true;
        }

        /* The read threw, as a read racing the sidecar's rename can on
           Windows: try again next frame. A retry that fails too waits for the
           safety read, so a file that stays unreadable is not hit every frame. */
        public void ReadFailed()
        {
            if (!_lastWasRetry) _retryPending = true;
        }

        /* After a read: true when the file had changed but only the safety
           read noticed, so the signal is missing or stale and the caller
           should open it afresh. A write that lands between the count and the
           read can trip this too; reopening then costs one open and nothing
           else. */
        public bool SignalMissed(bool fileChanged) => fileChanged && !_lastBySignal;
    }

    /* Just enough JSON for the sidecar's request file: objects, arrays,
       strings, numbers, true, false and null. Numbers come back as double. */
    internal static class MiniJson
    {
        public static object Parse(string json)
        {
            if (json == null) throw new FormatException("null input");
            int i = 0;
            object v = Value(json, ref i);
            Skip(json, ref i);
            if (i != json.Length) throw new FormatException($"trailing data at {i}");
            return v;
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object Value(string s, ref int i)
        {
            Skip(s, ref i);
            if (i >= s.Length) throw new FormatException("unexpected end");
            char c = s[i];
            if (c == '{') return ObjectAt(s, ref i);
            if (c == '[') return ArrayAt(s, ref i);
            if (c == '"') return StringAt(s, ref i);
            if (Word(s, ref i, "true")) return true;
            if (Word(s, ref i, "false")) return false;
            if (Word(s, ref i, "null")) return null;
            return NumberAt(s, ref i);
        }

        private static bool Word(string s, ref int i, string word)
        {
            if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) return false;
            i += word.Length;
            return true;
        }

        private static Dictionary<string, object> ObjectAt(string s, ref int i)
        {
            var o = new Dictionary<string, object>(StringComparer.Ordinal);
            i++;
            Skip(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return o; }
            while (true)
            {
                Skip(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new FormatException($"expected a key at {i}");
                string key = StringAt(s, ref i);
                Skip(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException($"expected ':' at {i}");
                i++;
                o[key] = Value(s, ref i);
                Skip(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; return o; }
                throw new FormatException($"expected ',' or '}}' at {i}");
            }
        }

        private static List<object> ArrayAt(string s, ref int i)
        {
            var a = new List<object>();
            i++;
            Skip(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return a; }
            while (true)
            {
                a.Add(Value(s, ref i));
                Skip(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; return a; }
                throw new FormatException($"expected ',' or ']' at {i}");
            }
        }

        private static string StringAt(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++;
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) break;
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("short \\u escape");
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: throw new FormatException($"bad escape at {i - 1}");
                }
            }
            throw new FormatException("unterminated string");
        }

        private static double NumberAt(string s, ref int i)
        {
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == start
                || !double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                throw new FormatException($"bad value at {start}");
            return d;
        }
    }
}
