using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Kerbcast
{
    /*
     * A kept camera's record as bytes for a save, so it comes back with the
     * history it looks into. Bytes rather than ConfigNode values: a part's
     * title or a craft's name can hold "//", braces or a line break, which a
     * ConfigNode value cannot carry. Pure, so the format is tested headless.
     */
    internal static class KeptCameraSave
    {
        private const byte Format = 1;
        /* Far more transforms than any part has between itself and its camera and joints. */
        private const int MaxChainNodes = 1024;

        public static byte[] Write(KeptCameraRecord r)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                var m = r.Mount;
                w.Write(Format);
                w.Write(r.FlightId);
                w.Write(r.PartEndUt);
                w.Write(r.PartSurvived);
                w.Write(r.PartDestroyed);
                w.Write(r.PanYaw);
                w.Write(r.PanPitch);
                w.Write(r.Fov);
                w.Write(m.PartPersistentId);
                w.Write(m.PartFlightId);
                Text(w, m.PartName);
                Text(w, m.PartTitle);
                Text(w, m.CameraName);
                Text(w, m.VesselDisplayName);
                w.Write(m.CraftPersistentId);
                w.Write(m.CraftId.ToByteArray());
                Text(w, m.CameraTransformName);
                Vec(w, m.CameraPosition);
                Vec(w, m.CameraForward);
                Vec(w, m.CameraUp);
                w.Write(m.DefaultFieldOfView);
                w.Write(m.NearClip);
                w.Write(m.FilterMode);
                w.Write(m.HasZoom);
                w.Write(m.FovMin);
                w.Write(m.FovMax);
                var nodes = m.Chain.Nodes;
                w.Write(nodes.Count);
                foreach (var n in nodes)
                {
                    Text(w, n.Name);
                    w.Write(n.Parent);
                    Vec(w, n.Position);
                    w.Write(n.Rotation.X); w.Write(n.Rotation.Y); w.Write(n.Rotation.Z); w.Write(n.Rotation.W);
                    Vec(w, n.Scale);
                }
                var targets = new List<KeyValuePair<string, int>>(m.Chain.Targets);
                w.Write(targets.Count);
                foreach (var t in targets)
                {
                    w.Write(t.Key);
                    w.Write(t.Value);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        /* The record in `data`, or null for anything that cannot be read or trusted, with why. Never throws. */
        public static KeptCameraRecord Read(byte[] data, out string error)
        {
            error = null;
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data, false), Encoding.UTF8))
                {
                    byte format = r.ReadByte();
                    if (format != Format) throw new InvalidDataException($"kept camera format {format}");
                    var record = new KeptCameraRecord
                    {
                        FlightId = r.ReadUInt32(),
                        PartEndUt = r.ReadDouble(),
                        PartSurvived = r.ReadBoolean(),
                        PartDestroyed = r.ReadBoolean(),
                        PanYaw = r.ReadSingle(),
                        PanPitch = r.ReadSingle(),
                        Fov = r.ReadSingle(),
                    };
                    if (double.IsNaN(record.PartEndUt) || double.IsInfinity(record.PartEndUt)) throw new InvalidDataException("part end");
                    var m = new KeptMountData
                    {
                        PartPersistentId = r.ReadUInt32(),
                        PartFlightId = r.ReadUInt32(),
                        PartName = Text(r),
                        PartTitle = Text(r),
                        CameraName = Text(r),
                        VesselDisplayName = Text(r),
                        CraftPersistentId = r.ReadUInt32(),
                        CraftId = new Guid(Bytes(r, 16)),
                        CameraTransformName = Text(r),
                        CameraPosition = Vec(r),
                        CameraForward = Vec(r),
                        CameraUp = Vec(r),
                        DefaultFieldOfView = Finite(r.ReadSingle()),
                        NearClip = Finite(r.ReadSingle()),
                        FilterMode = r.ReadInt32(),
                        HasZoom = r.ReadBoolean(),
                        FovMin = Finite(r.ReadSingle()),
                        FovMax = Finite(r.ReadSingle()),
                    };
                    int count = r.ReadInt32();
                    if (count < 1 || count > MaxChainNodes) throw new InvalidDataException($"{count} transforms");
                    var nodes = new ChainNode[count];
                    for (int i = 0; i < count; i++)
                        nodes[i] = new ChainNode
                        {
                            Name = Text(r),
                            Parent = r.ReadInt32(),
                            Position = Vec(r),
                            Rotation = new DQuat(Finite(r.ReadDouble()), Finite(r.ReadDouble()), Finite(r.ReadDouble()), Finite(r.ReadDouble())),
                            Scale = Vec(r),
                        };
                    int targetCount = r.ReadInt32();
                    if (targetCount < 0 || targetCount > MaxChainNodes) throw new InvalidDataException($"{targetCount} named transforms");
                    var targets = new List<KeyValuePair<string, int>>(targetCount);
                    for (int i = 0; i < targetCount; i++) targets.Add(new KeyValuePair<string, int>(r.ReadString(), r.ReadInt32()));
                    m.Chain = MountChain.From(nodes, targets) ?? throw new InvalidDataException("transforms out of order");
                    if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("bytes after the record");
                    record.Mount = m;
                    return record;
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        private const byte CrewFormat = 1;

        /* A kept kerbal camera's record (KeptCameraRecord.Kerbal), which has no part to describe. */
        public static byte[] WriteCrew(KeptCameraRecord r)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(CrewFormat);
                w.Write(r.FlightId);
                w.Write(r.PartEndUt);
                w.Write(r.Kerbal ?? "");
                w.Write(r.KerbalPersistentId);
                Text(w, r.CameraName);
                Text(w, r.VesselName);
                Text(w, r.CrewLocation);
                w.Flush();
                return ms.ToArray();
            }
        }

        /* WriteCrew's record in `data`, or null with why. Never throws. */
        public static KeptCameraRecord ReadCrew(byte[] data, out string error)
        {
            error = null;
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data, false), Encoding.UTF8))
                {
                    byte format = r.ReadByte();
                    if (format != CrewFormat) throw new InvalidDataException($"kept kerbal camera format {format}");
                    var record = new KeptCameraRecord { FlightId = r.ReadUInt32(), PartEndUt = Finite(r.ReadDouble()), Kerbal = r.ReadString() };
                    if (record.Kerbal.Length == 0) throw new InvalidDataException("no kerbal");
                    record.KerbalPersistentId = r.ReadUInt32();
                    record.CameraName = Text(r);
                    record.VesselName = Text(r);
                    record.CrewLocation = Text(r);
                    if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("bytes after the record");
                    return record;
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        private static void Text(BinaryWriter w, string s)
        {
            w.Write(s != null);
            if (s != null) w.Write(s);
        }

        private static string Text(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

        private static void Vec(BinaryWriter w, DVec3 v)
        {
            w.Write(v.X);
            w.Write(v.Y);
            w.Write(v.Z);
        }

        private static DVec3 Vec(BinaryReader r) => new DVec3(Finite(r.ReadDouble()), Finite(r.ReadDouble()), Finite(r.ReadDouble()));

        private static byte[] Bytes(BinaryReader r, int n)
        {
            var b = r.ReadBytes(n);
            if (b.Length != n) throw new EndOfStreamException();
            return b;
        }

        private static double Finite(double v) =>
            double.IsNaN(v) || double.IsInfinity(v) ? throw new InvalidDataException("a number that is not finite") : v;

        private static float Finite(float v) =>
            float.IsNaN(v) || float.IsInfinity(v) ? throw new InvalidDataException("a number that is not finite") : v;
    }
}
