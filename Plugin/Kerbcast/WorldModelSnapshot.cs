using System;
using System.Collections.Generic;
using Kerbcast.Api;

namespace Kerbcast
{
    /* One craft's record as Kerbcast keeps it, copied out of the builder. */
    internal struct ModelRecord
    {
        public uint PersistentId;
        public CraftFixState State;
        public string Name;
        public string Kind;
        public string RefusalCode;
        public string RefusalText;

        public KinematicsKind Kinematics;
        public int BodyIndex;
        public double ValidFromUt;
        public double ValidUntilUt;

        public double Inclination;
        public double Eccentricity;
        public double SemiMajorAxis;
        public double Lan;
        public double ArgumentOfPeriapsis;
        public double MeanAnomalyAtEpoch;
        public double Epoch;

        public double StateUt;
        public Vec3d Position;
        public Vec3d Velocity;
        /* Net, gravity included; when HasAcceleration it replaces the body's gravity in propagation. */
        public bool HasAcceleration;
        public Vec3d Acceleration;

        public double Latitude;
        public double Longitude;
        public double Altitude;

        public bool HasUncertainty;
        public double UncertaintyRadiusM;
        public double RateMps;
        public double AccelMps2;
        public double SpeedCapMps;

        public bool HasAttitude;
        public double AttitudeUt;
        public Quatd Rotation;
        public Vec3d AngularVelocity;

        /* NaN when the provider gave no size. */
        public double RadiusM;

        /* Where the record sits in its snapshot's array, for the snapshot's per-record caches. */
        public int Index;
    }

    /*
     * A published world model in Kerbcast's own arrays. Each scope's records
     * sit in one range of the array, sorted by persistentId, so a lookup is a
     * binary search. Its records are immutable once the store swaps it in;
     * only the per-record path cache is written after, lazily, on the thread
     * that captures it (the main thread). The store refills a recycled one
     * only after no frame can still be reading it.
     */
    internal sealed class WorldModelSnapshot
    {
        /* Alias chains longer than this are treated as a loop and stop. */
        private const int MaxAliasHops = 16;

        /*
         * A record as stored: a place's numbers share ten slots, since no
         * record has more than one kind of place, and the text and attitude
         * sit in tables of their own. It holds no reference, so the garbage
         * collector never scans the records of the many snapshots kept for
         * earlier instants.
         */
        private struct Packed
        {
            public uint PersistentId;
            public byte State;
            public byte Kinematics;
            public bool HasAcceleration;
            public bool HasUncertainty;
            public int BodyIndex;
            /* The record's row in the text table. */
            public int Text;
            /* The record's row in the attitude table, -1 for none. */
            public int Attitude;
            public double ValidFromUt, ValidUntilUt;
            /* A conic's elements and epoch, a state vector's UT, position, velocity and acceleration, or a surface point's latitude, longitude and altitude. */
            public double P0, P1, P2, P3, P4, P5, P6, P7, P8, P9;
            public double UncertaintyRadiusM, RateMps, AccelMps2, SpeedCapMps;
            public double RadiusM;
        }

        private struct Attitude
        {
            public double Ut;
            public Quatd Rotation;
            public Vec3d AngularVelocity;
        }

        private struct TextRow
        {
            public string Name, Kind, RefusalCode, RefusalText;
        }

        /* A snapshot's text in the order published, one table for every kept snapshot in a row that says the same. */
        internal sealed class TextTable
        {
            private TextRow[] _rows;
            private int _count;
            /* The store's kept views that read this table. Main thread. */
            public int Views;

            public TextTable(int capacity) => _rows = new TextRow[capacity];

            public void Clear(int count)
            {
                if (_rows.Length < count) _rows = new TextRow[count];
                else Array.Clear(_rows, 0, _rows.Length);
                _count = count;
            }

            public void Set(int i, WorldModelRecord r) =>
                _rows[i] = new TextRow { Name = r.Name, Kind = r.Kind, RefusalCode = r.RefusalCode, RefusalText = r.RefusalText };

            public void Read(int i, ref ModelRecord r)
            {
                ref var t = ref _rows[i];
                r.Name = t.Name;
                r.Kind = t.Kind;
                r.RefusalCode = t.RefusalCode;
                r.RefusalText = t.RefusalText;
            }

            public bool Same(TextTable other)
            {
                if (_count != other._count) return false;
                for (int i = 0; i < _count; i++)
                    if (!SameLabels(i, other, i) || !string.Equals(_rows[i].RefusalText, other._rows[i].RefusalText, StringComparison.Ordinal)) return false;
                return true;
            }

            /* The refusal text is left out: it may count seconds, where the code is stable. */
            public bool SameLabels(int i, TextTable other, int j)
            {
                ref var a = ref _rows[i];
                ref var b = ref other._rows[j];
                return string.Equals(a.Name, b.Name, StringComparison.Ordinal) && string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
                    && string.Equals(a.RefusalCode, b.RefusalCode, StringComparison.Ordinal);
            }

            /* Each string counted in full, though a publisher may share them. */
            public long Bytes
            {
                get
                {
                    long n = 64 + 32L * _rows.Length;
                    for (int i = 0; i < _count; i++)
                        n += Of(_rows[i].Name) + Of(_rows[i].Kind) + Of(_rows[i].RefusalCode) + Of(_rows[i].RefusalText);
                    return n;
                }
            }

            private static long Of(string s) => string.IsNullOrEmpty(s) ? 0 : 32 + 2L * s.Length;
        }

        private static readonly Attitude[] NoAttitudes = new Attitude[0];

        private Packed[] _records = new Packed[16];
        private int _count;
        private TextTable _text = new TextTable(16);
        private Attitude[] _attitudes = NoAttitudes;
        /* Each conic or state-vector record's path, built on first read on the
           main thread; null until one is read. */
        private KeplerPath[] _paths;
        private PathState[] _pathStates;

        private enum PathState : byte { NotBuilt, Built, Failed }
        private readonly Dictionary<string, int> _scopeIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<int> _scopeStart = new List<int>();
        private readonly List<int> _scopeCount = new List<int>();
        private readonly Dictionary<uint, uint> _aliases = new Dictionary<uint, uint>();
        private readonly Dictionary<string, string> _bindings = new Dictionary<string, string>(StringComparer.Ordinal);

        public long Sequence { get; private set; }
        /* Unique to this fill across every publisher in the store's life, so memos key on it. */
        public long Generation { get; private set; }
        public long Epoch { get; private set; }
        public double KnowledgeUt { get; private set; }

        /* The store's frame counter when this snapshot stopped being current;
           long.MaxValue while it is current. */
        public long RetiredAt;

        /* The thread the store captured this snapshot on, the only one that may fill its path cache. */
        public int ReaderThread = -1;

        /* Held by the store's views of earlier instants, so never refilled: it goes to the GC once they let it go. Main thread. */
        public bool Kept;

        /* The store's frame counter when this snapshot was last handed out for an earlier instant, 0 once its paths are dropped. Main thread. */
        public long LentAt;

        public IReadOnlyDictionary<string, string> Bindings => _bindings;
        public int ScopeCount => _scopeStart.Count;
        public int RecordCount => _count;

        /* The store stamps a generation once the copy is accepted. */
        public void Stamp(long generation) => Generation = generation;

        /* Copies a builder with no error in it. */
        public void Fill(WorldModelBuilder builder)
        {
            Generation = 0;
            Sequence = builder.Sequence;
            Epoch = builder.Epoch;
            KnowledgeUt = builder.KnowledgeUt;
            RetiredAt = long.MaxValue;
            _scopeIndex.Clear();
            _scopeStart.Clear();
            _scopeCount.Clear();
            _aliases.Clear();
            _bindings.Clear();

            var records = builder.Records;
            if (_records.Length < records.Count) _records = new Packed[Math.Max(records.Count, _records.Length * 2)];
            _count = records.Count;
            _text.Clear(_count);
            int attitudes = 0;
            for (int i = 0; i < records.Count; i++)
                if (records[i].HasAttitude) attitudes++;
            if (_attitudes.Length < attitudes) _attitudes = new Attitude[attitudes];
            attitudes = 0;
            /* Scope may be called only once per key, so each scope's records are contiguous. */
            string scope = null;
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                if (scope == null || !string.Equals(scope, r.Scope, StringComparison.Ordinal))
                {
                    scope = r.Scope;
                    _scopeIndex[scope] = _scopeStart.Count;
                    _scopeStart.Add(i);
                    _scopeCount.Add(0);
                }
                _scopeCount[_scopeCount.Count - 1]++;
                _text.Set(i, r);
                _records[i] = Pack(r, i, r.HasAttitude ? attitudes : -1);
                if (r.HasAttitude)
                    _attitudes[attitudes++] = new Attitude { Ut = r.AttitudeUt, Rotation = r.Rotation, AngularVelocity = r.AngularVelocity };
            }
            for (int s = 0; s < _scopeStart.Count; s++)
                Array.Sort(_records, _scopeStart[s], _scopeCount[s], ByPersistentId.Instance);
            if (_pathStates != null) Array.Clear(_pathStates, 0, _pathStates.Length);
            foreach (var kv in builder.Bindings) _bindings[kv.Key] = kv.Value;
            foreach (var a in builder.Aliases) _aliases[a.Key] = a.Value;
        }

        /* The scope's index, -1 when the snapshot has no records for it. A
           bound scope with no records is still a scope that knows nothing. */
        public int ScopeOf(string key) => key != null && _scopeIndex.TryGetValue(key, out int i) ? i : -1;

        public int CountIn(int scope) => scope >= 0 && scope < _scopeCount.Count ? _scopeCount[scope] : 0;

        public ModelRecord RecordAt(int scope, int i) => Unpack(_scopeStart[scope] + i);

        public bool TryFind(int scope, uint persistentId, out ModelRecord record)
        {
            record = default;
            if (scope < 0 || scope >= _scopeStart.Count) return false;
            int lo = _scopeStart[scope], hi = lo + _scopeCount[scope] - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                uint pid = _records[mid].PersistentId;
                if (pid == persistentId)
                {
                    record = Unpack(mid);
                    return true;
                }
                if (pid < persistentId) lo = mid + 1;
                else hi = mid - 1;
            }
            return false;
        }

        /* The persistentId the model now knows `persistentId` as, following its aliases. */
        public uint Resolve(uint persistentId)
        {
            uint pid = persistentId;
            for (int hop = 0; hop < MaxAliasHops && _aliases.TryGetValue(pid, out uint next); hop++) pid = next;
            return pid;
        }

        /*
         * A positioned record's state at `ut` about its body's centre, in KSP's
         * fixed frame (see ZupFrame): a conic or a state vector on its path
         * (ballistic, or under its net acceleration), a surface point carried
         * by `body`'s rotation. False when it cannot be placed. Main thread
         * only, since the first read of a record builds its path.
         */
        public bool TryStateAt(in ModelRecord r, in KinematicsBody body, double ut, out DVec3 position, out DVec3 velocity)
        {
            position = velocity = default;
            if (!body.Known) return false;
            if (r.Kinematics == KinematicsKind.Surface)
            {
                position = body.SurfaceAt(r.Latitude, r.Longitude, r.Altitude, ut, out velocity);
                return Kinematics.Finite(position.X) && Kinematics.Finite(position.Y) && Kinematics.Finite(position.Z);
            }
            return TryPath(r, body, out var path) && path.TryAt(ut, out position, out velocity);
        }

        /* The record's conic, built once per fill. */
        public bool TryPath(in ModelRecord r, in KinematicsBody body, out KeplerPath path)
        {
            path = default;
            if (Environment.CurrentManagedThreadId != ReaderThread)
                throw new InvalidOperationException("WorldModelSnapshot.TryPath: only the thread that captured the snapshot may read paths");
            int i = r.Index;
            if (i < 0 || i >= _count || _records[i].PersistentId != r.PersistentId) return false;
            if (_paths == null || _paths.Length < _count)
            {
                _paths = new KeplerPath[_records.Length];
                _pathStates = new PathState[_records.Length];
            }
            if (_pathStates[i] == PathState.NotBuilt)
                _pathStates[i] = BuildPath(r, body, out _paths[i]) ? PathState.Built : PathState.Failed;
            if (_pathStates[i] != PathState.Built) return false;
            path = _paths[i];
            return true;
        }

        /* A conic or state-vector record's path about `body`; false for any other kind or one that cannot be built. */
        public static bool BuildPath(in ModelRecord r, in KinematicsBody body, out KeplerPath path)
        {
            path = default;
            if (r.Kinematics == KinematicsKind.Conic)
                return KeplerPath.TryFromElements(r.Inclination, r.Eccentricity, r.SemiMajorAxis, r.Lan,
                    r.ArgumentOfPeriapsis, r.MeanAnomalyAtEpoch, r.Epoch, body.Mu, out path);
            if (r.Kinematics == KinematicsKind.StateVector && r.HasAcceleration)
                return KeplerPath.TryAccelerated(new DVec3(r.Position.X, r.Position.Y, r.Position.Z),
                    new DVec3(r.Velocity.X, r.Velocity.Y, r.Velocity.Z),
                    new DVec3(r.Acceleration.X, r.Acceleration.Y, r.Acceleration.Z), r.StateUt, r.ValidFromUt, r.ValidUntilUt, out path);
            if (r.Kinematics == KinematicsKind.StateVector)
                return KeplerPath.TryFromState(new DVec3(r.Position.X, r.Position.Y, r.Position.Z),
                    new DVec3(r.Velocity.X, r.Velocity.Y, r.Velocity.Z), r.StateUt, body.Mu, out path, body.Radius);
            return false;
        }

        public string ScopeForSite(string siteKey) =>
            siteKey != null && _bindings.TryGetValue(siteKey, out var scope) ? scope : null;

        /* Lets the path cache go; a later read builds the paths again. Main thread. */
        public void DropPaths()
        {
            _paths = null;
            _pathStates = null;
        }

        /* Takes over the path cache of `old`, which drops it, when this snapshot has none. Main thread. */
        public void TakePaths(WorldModelSnapshot old)
        {
            if (_paths == null && old._paths != null && old._paths.Length >= _count)
            {
                _paths = old._paths;
                _pathStates = old._pathStates;
                Array.Clear(_pathStates, 0, _pathStates.Length);
            }
            old.DropPaths();
        }

        internal TextTable Text => _text;

        /* Reads the text from the table of `other` when it says the same, so the two hold one. Main thread, for a kept snapshot. */
        public void ShareText(WorldModelSnapshot other)
        {
            if (!ReferenceEquals(_text, other._text) && _text.Same(other._text)) _text = other._text;
        }

        /* What the snapshot holds in memory, its text table and path cache apart. */
        public long Bytes =>
            1024 + 160L * _records.Length + 64L * _attitudes.Length + 64L * (_scopeIndex.Count + _bindings.Count) + 40L * _aliases.Count;

        /* A craft this far, in metres, from where an earlier record leads was corrected rather than flown. */
        private const double JumpM = 250.0;
        /* Added for a state vector, as a part of how far the craft went. */
        private const double JumpPart = 0.02;
        /* Stands in for the radius of a body not known, large so that a surface point is taken to have moved far. */
        private const double UnknownRadiusM = 1e7;

        /*
         * Whether this snapshot can answer in place of `next`, a later one
         * that held until `untilUt`: both know the same craft, in the same
         * states and under the same labels, from the same sites, and only
         * where the craft are has moved on. A record here that would end
         * before the one in `next` cannot stand in for it. `bodyOf` gives a
         * body by its index, null when none can be asked.
         */
        public bool StandsInFor(WorldModelSnapshot next, double untilUt, Func<int, KinematicsBody> bodyOf)
        {
            int bodyIndex = -1;
            var body = default(KinematicsBody);
            if (Epoch != next.Epoch || _count != next._count || _scopeStart.Count != next._scopeStart.Count
                || !Same(_bindings, next._bindings) || !Same(_aliases, next._aliases)) return false;
            foreach (var kv in _scopeIndex)
            {
                int other = next.ScopeOf(kv.Key);
                if (other < 0 || _scopeCount[kv.Value] != next._scopeCount[other]) return false;
                int a = _scopeStart[kv.Value], b = next._scopeStart[other];
                for (int i = 0, n = _scopeCount[kv.Value]; i < n; i++)
                {
                    ref var r = ref _records[a + i];
                    ref var later = ref next._records[b + i];
                    if (bodyOf != null && r.State == (byte)CraftFixState.Positioned && r.BodyIndex != bodyIndex)
                    {
                        bodyIndex = r.BodyIndex;
                        body = bodyOf(bodyIndex);
                    }
                    if (!Drifted(r, later, untilUt, body) || !_text.SameLabels(r.Text, next._text, later.Text)) return false;
                }
            }
            return true;
        }

        private static bool Drifted(in Packed a, in Packed b, double untilUt, in KinematicsBody body)
        {
            if (a.PersistentId != b.PersistentId || a.State != b.State || a.Kinematics != b.Kinematics || a.BodyIndex != b.BodyIndex
                || a.HasAcceleration != b.HasAcceleration || a.HasUncertainty != b.HasUncertainty || a.Attitude < 0 != b.Attitude < 0) return false;
            if (double.IsNaN(a.RadiusM) != double.IsNaN(b.RadiusM) || Math.Abs(a.RadiusM - b.RadiusM) > 0.1 * a.RadiusM) return false;
            if (a.State != (byte)CraftFixState.Positioned) return true;
            if (a.ValidFromUt > b.ValidFromUt || a.ValidUntilUt < Math.Min(b.ValidUntilUt, untilUt)) return false;
            switch ((KinematicsKind)a.Kinematics)
            {
                case KinematicsKind.Conic:
                    return SamePath(a, b, untilUt, body.Mu);
                case KinematicsKind.StateVector:
                    /* However it is pushed, a craft flown from one state to the next covers close to its mean velocity times the time between. */
                    double half = 0.5 * (b.P0 - a.P0);
                    double wx = half * (a.P4 + b.P4), wy = half * (a.P5 + b.P5), wz = half * (a.P6 + b.P6);
                    double ox = b.P1 - a.P1 - wx, oy = b.P2 - a.P2 - wy, oz = b.P3 - a.P3 - wz;
                    double allowed = JumpM + JumpPart * Math.Sqrt(wx * wx + wy * wy + wz * wz);
                    return ox * ox + oy * oy + oz * oz <= allowed * allowed;
                case KinematicsKind.Surface:
                    double radius = (body.Known ? body.Radius : UnknownRadiusM) + Math.Max(a.P2, b.P2);
                    double north = (b.P0 - a.P0) * Kinematics.Deg2Rad * radius;
                    double east = Math.IEEERemainder(b.P1 - a.P1, 360.0) * Kinematics.Deg2Rad * radius * Math.Cos(a.P0 * Kinematics.Deg2Rad);
                    double up = b.P2 - a.P2;
                    return north * north + east * east + up * up <= JumpM * JumpM;
                default:
                    return true;
            }
        }

        /*
         * Whether two conics put the craft within JumpM of each other from
         * the later record's start to `untilUt`. Places are compared, not
         * elements: on a near-circular or level orbit the angles swing widely
         * while the craft stays put.
         */
        private static bool SamePath(in Packed a, in Packed b, double untilUt, double mu)
        {
            if (a.P0 == b.P0 && a.P1 == b.P1 && a.P2 == b.P2 && a.P3 == b.P3 && a.P4 == b.P4 && a.P5 == b.P5 && a.P6 == b.P6) return true;
            double from = b.ValidFromUt;
            if (!KeplerPath.TryFromElements(a.P0, a.P1, a.P2, a.P3, a.P4, a.P5, a.P6, mu, out var pa) || !pa.TryAt(from, out var ra, out var va)
                || !KeplerPath.TryFromElements(b.P0, b.P1, b.P2, b.P3, b.P4, b.P5, b.P6, mu, out var pb) || !pb.TryAt(from, out var rb, out var vb)) return false;
            return (rb - ra).Magnitude + (vb - va).Magnitude * Math.Max(0.0, untilUt - from) <= JumpM;
        }

        private static bool Same<TKey, TValue>(Dictionary<TKey, TValue> a, Dictionary<TKey, TValue> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
                if (!b.TryGetValue(kv.Key, out var v) || !EqualityComparer<TValue>.Default.Equals(v, kv.Value)) return false;
            return true;
        }

        private static Packed Pack(WorldModelRecord r, int text, int attitude)
        {
            var p = new Packed
            {
                PersistentId = r.PersistentId,
                State = (byte)ToState(r.State),
                Kinematics = (byte)r.Kinematics,
                HasAcceleration = r.HasAcceleration,
                HasUncertainty = r.HasUncertainty,
                BodyIndex = r.BodyIndex,
                Text = text,
                Attitude = attitude,
                ValidFromUt = r.ValidFromUt,
                ValidUntilUt = r.ValidUntilUt,
                UncertaintyRadiusM = r.UncertaintyRadiusM,
                RateMps = r.RateMps,
                AccelMps2 = r.AccelMps2,
                SpeedCapMps = r.SpeedCapMps,
                RadiusM = r.RadiusM,
            };
            switch (r.Kinematics)
            {
                case KinematicsKind.Conic:
                    p.P0 = r.Inclination;
                    p.P1 = r.Eccentricity;
                    p.P2 = r.SemiMajorAxis;
                    p.P3 = r.Lan;
                    p.P4 = r.ArgumentOfPeriapsis;
                    p.P5 = r.MeanAnomalyAtEpoch;
                    p.P6 = r.Epoch;
                    break;
                case KinematicsKind.StateVector:
                    p.P0 = r.StateUt;
                    p.P1 = r.Position.X;
                    p.P2 = r.Position.Y;
                    p.P3 = r.Position.Z;
                    p.P4 = r.Velocity.X;
                    p.P5 = r.Velocity.Y;
                    p.P6 = r.Velocity.Z;
                    p.P7 = r.Acceleration.X;
                    p.P8 = r.Acceleration.Y;
                    p.P9 = r.Acceleration.Z;
                    break;
                case KinematicsKind.Surface:
                    p.P0 = r.Latitude;
                    p.P1 = r.Longitude;
                    p.P2 = r.Altitude;
                    break;
            }
            return p;
        }

        private ModelRecord Unpack(int i)
        {
            ref var p = ref _records[i];
            var r = new ModelRecord
            {
                Index = i,
                PersistentId = p.PersistentId,
                State = (CraftFixState)p.State,
                Kinematics = (KinematicsKind)p.Kinematics,
                HasAcceleration = p.HasAcceleration,
                HasUncertainty = p.HasUncertainty,
                BodyIndex = p.BodyIndex,
                ValidFromUt = p.ValidFromUt,
                ValidUntilUt = p.ValidUntilUt,
                UncertaintyRadiusM = p.UncertaintyRadiusM,
                RateMps = p.RateMps,
                AccelMps2 = p.AccelMps2,
                SpeedCapMps = p.SpeedCapMps,
                RadiusM = p.RadiusM,
            };
            switch (r.Kinematics)
            {
                case KinematicsKind.Conic:
                    r.Inclination = p.P0;
                    r.Eccentricity = p.P1;
                    r.SemiMajorAxis = p.P2;
                    r.Lan = p.P3;
                    r.ArgumentOfPeriapsis = p.P4;
                    r.MeanAnomalyAtEpoch = p.P5;
                    r.Epoch = p.P6;
                    break;
                case KinematicsKind.StateVector:
                    r.StateUt = p.P0;
                    r.Position = new Vec3d(p.P1, p.P2, p.P3);
                    r.Velocity = new Vec3d(p.P4, p.P5, p.P6);
                    r.Acceleration = new Vec3d(p.P7, p.P8, p.P9);
                    break;
                case KinematicsKind.Surface:
                    r.Latitude = p.P0;
                    r.Longitude = p.P1;
                    r.Altitude = p.P2;
                    break;
            }
            _text.Read(p.Text, ref r);
            if (p.Attitude >= 0)
            {
                ref var a = ref _attitudes[p.Attitude];
                r.HasAttitude = true;
                r.AttitudeUt = a.Ut;
                r.Rotation = a.Rotation;
                r.AngularVelocity = a.AngularVelocity;
            }
            return r;
        }

        private static CraftFixState ToState(Api.CraftFixState s)
        {
            switch (s)
            {
                case Api.CraftFixState.Refused: return CraftFixState.Refused;
                case Api.CraftFixState.Positioned: return CraftFixState.Positioned;
                case Api.CraftFixState.Listed: return CraftFixState.Listed;
                default: return CraftFixState.Unknown;
            }
        }

        private sealed class ByPersistentId : IComparer<Packed>
        {
            public static readonly ByPersistentId Instance = new ByPersistentId();
            public int Compare(Packed a, Packed b) => a.PersistentId.CompareTo(b.PersistentId);
        }
    }

    internal static class ModelRules
    {
        /* The record's uncertainty radius at `ut` in metres; 0 for a record that gave none. */
        public static double UncertaintyAt(in ModelRecord r, double ut) =>
            r.HasUncertainty ? Kinematics.UncertaintyAt(r.UncertaintyRadiusM, r.RateMps, r.AccelMps2, r.SpeedCapMps, ut - r.ValidFromUt) : 0.0;

        /*
         * The uncertainty radius at `ut` for a place read back along the
         * record's own path before its ValidFromUt as well as after: the bound
         * grows with the distance from the start either way, since the path is
         * as unsure of where the craft was as of where it will be.
         */
        public static double UncertaintyAlong(in ModelRecord r, double ut) =>
            r.HasUncertainty ? Kinematics.UncertaintyAt(r.UncertaintyRadiusM, r.RateMps, r.AccelMps2, r.SpeedCapMps, Math.Abs(ut - r.ValidFromUt)) : 0.0;

        /*
         * A record's state at `ut`, before any position is computed. A
         * positioned record outside its window, or on a body index this game
         * does not have (`bodyKnown`), reads refused with the stale code; refused and
         * listed records read as given.
         */
        public static CraftFixState StateAt(in ModelRecord r, double ut, Func<int, bool> bodyKnown, out string refusalCode)
        {
            refusalCode = r.RefusalCode;
            if (r.State != CraftFixState.Positioned) return r.State;
            if (!(ut >= r.ValidFromUt && ut <= r.ValidUntilUt) || !bodyKnown(r.BodyIndex))
            {
                refusalCode = CommandCameraMath.RefusalStale;
                return CraftFixState.Refused;
            }
            return CraftFixState.Positioned;
        }
    }

    /* What a source holds about one craft before any position is computed. */
    internal struct ModelFix
    {
        public CraftFixState State;
        public uint PersistentId;
        public string Name;
        public string Kind;
        public double RadiusM;
        public string RefusalCode;
        public string RefusalText;
        /* The record and its scope, when there is one. */
        public ModelRecord Record;
        public int Scope;
    }

    /*
     * Reading a frame's view from one site: the bound scope, the model's
     * aliases, then the record's state at a UT. No record, no binding or no
     * snapshot is unknown. A stale view refuses every record it has.
     */
    internal static class ModelLookup
    {
        /* The scope `siteKey` reads in this view, -1 for none: nothing published, an unbound site, or a scope with no records. */
        public static int ScopeFor(in WorldModelView view, string siteKey, out bool bound)
        {
            bound = false;
            if (view.Snapshot == null) return -1;
            string scope = view.Snapshot.ScopeForSite(siteKey);
            bound = scope != null;
            return bound ? view.Snapshot.ScopeOf(scope) : -1;
        }

        /* `ut` NaN asks only whether the craft is known, not where. */
        public static ModelFix Find(in WorldModelView view, int scope, uint persistentId, double ut, Func<int, bool> bodyKnown)
        {
            if (persistentId == 0 || scope < 0 || view.Snapshot == null
                || !view.Snapshot.TryFind(scope, view.Snapshot.Resolve(persistentId), out var r))
                return new ModelFix { State = CraftFixState.Unknown, PersistentId = persistentId, Name = "", Kind = "", RadiusM = double.NaN, Scope = -1 };
            return Of(view, scope, r, ut, bodyKnown);
        }

        public static ModelFix Of(in WorldModelView view, int scope, ModelRecord r, double ut, Func<int, bool> bodyKnown)
        {
            var fix = new ModelFix
            {
                PersistentId = r.PersistentId,
                Name = r.Name ?? "",
                Kind = r.Kind ?? "",
                RadiusM = r.RadiusM,
                RefusalText = r.RefusalText,
                Record = r,
                Scope = scope,
            };
            if (view.Mode == WorldModelMode.Stale)
            {
                fix.State = CraftFixState.Refused;
                fix.RefusalCode = CommandCameraMath.RefusalStale;
                fix.RefusalText = null;
                return fix;
            }
            fix.State = double.IsNaN(ut) && r.State == CraftFixState.Positioned
                ? CraftFixState.Positioned
                : ModelRules.StateAt(r, ut, bodyKnown, out fix.RefusalCode);
            if (fix.State != CraftFixState.Refused) fix.RefusalCode = null;
            return fix;
        }
    }
}
