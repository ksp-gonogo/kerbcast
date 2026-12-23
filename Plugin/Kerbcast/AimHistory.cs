using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* Where a camera pointed and how wide its view was, in degrees. */
    internal struct CameraAim
    {
        public float Yaw, Pitch, Fov;
    }

    /*
     * Where each camera was aimed over the history's horizon, by camera id and
     * apart from the camera itself: a camera that is torn down and built again
     * under the same id adds to the same record. While no camera records under
     * an id, nobody can turn that camera, so its last aim holds until the
     * next camera under the id records. A camera never recorded has no aim,
     * nor has one after its part has gone, and a read says so.
     *
     * At most MaxCameras cameras of MaxCorners corners of 20 bytes, 5 MB if
     * every one were full; a camera at rest takes two corners. A camera that moves too
     * much to fit keeps its whole span with a wider tolerance rather than
     * losing its oldest part.
     */
    internal sealed class AimHistory
    {
        public const int MaxCameras = 64;
        public const int MaxCorners = 4096;
        /* A record strays from the true aim by at most this part of the view's width, and by at most PanToleranceDeg. */
        private const float ViewFraction = 0.002f;
        private const float PanToleranceDeg = 0.05f;
        private const float MaxScale = 4096f;

        private sealed class Record
        {
            public readonly MotionLine Line = new MotionLine(3, 8);
            /* The camera object recording now, or null. */
            public object Writer;
            public float Scale = 1;
        }

        private readonly Dictionary<uint, Record> _cameras = new Dictionary<uint, Record>();
        private readonly List<uint> _scratch = new List<uint>();

        /* Cameras that must keep their aims when there are too many of them, or null for none. */
        public Func<uint, bool> Held { get; set; }

        public int CameraCount => _cameras.Count;

        public int CornerCount
        {
            get
            {
                int n = 0;
                foreach (var r in _cameras.Values) n += r.Line.Count;
                return n;
            }
        }

        /* The aim of `camera` at `ut`, which `writer`, the camera object now under that id, shows. */
        public void Observe(uint camera, object writer, double ut, float yaw, float pitch, float fov)
        {
            if (!Finite(yaw) || !Finite(pitch) || !Finite(fov)) return;
            if (!_cameras.TryGetValue(camera, out var r))
            {
                if (_cameras.Count >= MaxCameras) DropOldest();
                _cameras[camera] = r = new Record();
            }
            if (!ReferenceEquals(r.Writer, writer))
            {
                /* The aim held since the last camera went stands until this one's first, which may differ: a reloaded craft's pan starts again at rest. */
                r.Writer = writer;
                r.Line.Jump(ut, yaw, pitch, fov);
            }
            else
            {
                Tolerances(r, fov, out float pan, out float zoom);
                r.Line.Push(ut, yaw, pitch, fov, pan, pan, zoom);
            }
            if (r.Line.Count >= MaxCorners) Thin(r);
        }

        /* `writer` stops showing `camera`, whose aim holds until another camera records under its id. One that has already been replaced ends nothing. */
        public void End(uint camera, object writer)
        {
            if (!_cameras.TryGetValue(camera, out var r) || !ReferenceEquals(r.Writer, writer)) return;
            r.Writer = null;
        }

        /* `camera` stood as last seen until `ut`, when its part went. Its record is whole up to then and says nothing after. */
        public void EndAt(uint camera, double ut)
        {
            if (!_cameras.TryGetValue(camera, out var r)) return;
            r.Line.CloseAt(ut);
            r.Writer = null;
        }

        /* The aim of `camera` at `ut`, or false when none was recorded for that instant. */
        public bool TryAimAt(uint camera, double ut, out CameraAim aim)
        {
            aim = default;
            if (!_cameras.TryGetValue(camera, out var r) || !r.Line.TryRead(ut, out float yaw, out float pitch, out float fov, out _, out _)) return false;
            aim = new CameraAim { Yaw = yaw, Pitch = pitch, Fov = fov };
            return true;
        }

        public void Trim(double floor)
        {
            _scratch.Clear();
            foreach (var kv in _cameras)
            {
                var r = kv.Value;
                r.Line.Trim(floor);
                if (r.Line.Count == 0) _scratch.Add(kv.Key);
                else if (r.Scale > 1 && r.Line.Count < MaxCorners / 4) r.Scale /= 2;
            }
            foreach (var id in _scratch) _cameras.Remove(id);
        }

        /* Nothing after `ut` happened; a camera still there starts a new stretch with its next aim. */
        public void Rewind(double ut)
        {
            _scratch.Clear();
            foreach (var kv in _cameras)
            {
                kv.Value.Line.Rewind(ut);
                kv.Value.Line.Close();
                kv.Value.Writer = null;
                if (kv.Value.Line.Count == 0) _scratch.Add(kv.Key);
            }
            foreach (var id in _scratch) _cameras.Remove(id);
        }

        public void Clear() => _cameras.Clear();

        /* Every camera's id and record, for a save. */
        internal IEnumerable<KeyValuePair<uint, MotionLine>> Lines
        {
            get { foreach (var kv in _cameras) yield return new KeyValuePair<uint, MotionLine>(kv.Key, kv.Value.Line); }
        }

        /* An empty record for a camera read back from a save, or null past the limit or for an id already there. */
        internal MotionLine Restore(uint camera)
        {
            if (_cameras.Count >= MaxCameras || _cameras.ContainsKey(camera)) return null;
            var r = new Record();
            _cameras[camera] = r;
            return r.Line;
        }

        private static void Tolerances(Record r, float fov, out float pan, out float zoom)
        {
            zoom = Math.Abs(fov) * ViewFraction * r.Scale;
            pan = Math.Min(zoom, PanToleranceDeg * r.Scale);
        }

        private static void Thin(Record r)
        {
            while (r.Line.Count > MaxCorners / 2 && r.Scale < MaxScale)
            {
                r.Scale *= 2;
                Tolerances(r, NarrowestFov(r.Line), out float pan, out float zoom);
                r.Line.Refit(pan, pan, zoom);
            }
            /* Nothing but breaks and jumps left: only then does the oldest part go. */
            if (r.Line.Count > MaxCorners / 2) r.Line.RemoveFirst(r.Line.Count - MaxCorners / 2);
        }

        private static float NarrowestFov(MotionLine line)
        {
            float least = float.PositiveInfinity;
            for (int i = 0; i < line.Count; i++)
            {
                float fov = Math.Abs(line.ValueAt(i, 2));
                if (fov < least) least = fov;
            }
            return Finite(least) ? least : 0;
        }

        private void DropOldest()
        {
            uint oldest = 0;
            double ut = double.PositiveInfinity;
            bool heldToo = true;
            foreach (var kv in _cameras)
            {
                double last = kv.Value.Line.Count > 0 ? kv.Value.Line.LastUt : double.NegativeInfinity;
                bool held = Held != null && Held(kv.Key);
                if (held != heldToo ? held : last > ut) continue;
                ut = last;
                oldest = kv.Key;
                heldToo = held;
            }
            _cameras.Remove(oldest);
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }
}
