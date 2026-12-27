using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace Kerbcast
{
    /*
     * The ground for every camera showing a recorded instant (PastGround):
     * found or made for a camera when someone watches it and its path comes
     * near a body (PastGroundShares), built within one slice of time a frame
     * for all of them, and dropped once nobody has watched for a little while.
     */
    internal sealed class PastGrounds : IDisposable
    {
        /* One watched camera's recorded path, and the first body it comes near. */
        private sealed class Follower
        {
            public readonly PastGroundPath Path = new PastGroundPath();
            public readonly Vector3d[] Lenses = new Vector3d[PastGroundPath.MaxPoints];
            public int Count;
            /* Null while none of the path needs ground. */
            public CelestialBody On;
            public float WatchedAt;
        }

        private readonly Dictionary<uint, Follower> _followers = new Dictionary<uint, Follower>();
        private readonly List<uint> _gone = new List<uint>();
        private readonly PastGroundShares<CelestialBody, PastGround> _shares = new PastGroundShares<CelestialBody, PastGround>(
            (craft, body) => new PastGround($"{craft}_{body.bodyName}"), g => g.Dispose());
        private readonly DVec3[] _points = new DVec3[PastGroundPath.MaxPoints];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Func<double> _clockMs;
        private readonly Action<int, double> _work;
        /* Since when, in real seconds, and for how many frames, a camera has waited for its ground; NaN while none does. */
        private float _waitingSince = float.NaN;
        private int _waitingFrames;
        private double _waitingMs, _waitingWorstMs;

        public PastGrounds()
        {
            _clockMs = () => _clock.Elapsed.TotalMilliseconds;
            _work = (i, ms) => _shares[i].Work(ms);
        }

        /* Once a frame, outside any render and before the cameras' own. */
        public void Tend(List<ICamera> cameras, ShownTimes times, double now, uint epoch, int frame, float realNow)
        {
            bool waiting = false;
            for (int i = 0; i < cameras.Count; i++)
            {
                if (!(cameras[i] is KerbcastCamera cam)) continue;
                bool refused = false;
                cam.PastGround = cam.Subscribed && times.TryShown(cam.FlightId, now, out double shown)
                    ? GroundFor(cam, shown, now, epoch, frame, realNow, out refused) : null;
                cam.GroundRefused = refused;
                waiting |= cam.PastGround != null && cam.WaitsForGround;
            }
            NoteWaiting(waiting, realNow);
            _shares.Expire(realNow);
            foreach (var kv in _followers)
                if (realNow - kv.Value.WatchedAt >= PastGroundShares<CelestialBody, PastGround>.DropAfterS) _gone.Add(kv.Key);
            for (int i = 0; i < _gone.Count; i++) _followers.Remove(_gone[i]);
            _gone.Clear();
            double from = _clockMs();
            PastGroundBudget.Share(_shares.Count, frame, PastGroundBudget.For(waiting), _clockMs, _work);
            if (!waiting) return;
            double spent = _clockMs() - from;
            _waitingMs += spent;
            _waitingWorstMs = Math.Max(_waitingWorstMs, spent);
        }

        /* Logs each stretch of frames built on the larger slice: how long it lasted and what it cost. */
        private void NoteWaiting(bool waiting, float realNow)
        {
            if (waiting)
            {
                if (float.IsNaN(_waitingSince))
                {
                    _waitingSince = realNow;
                    _waitingFrames = 0;
                    _waitingMs = _waitingWorstMs = 0;
                }
                _waitingFrames++;
                return;
            }
            if (float.IsNaN(_waitingSince)) return;
            UnityEngine.Debug.Log($"[Kerbcast][GROUND] event=ground-waited forMs={(realNow - _waitingSince) * 1000:F0} frames={_waitingFrames} "
                + $"builtMs={_waitingMs:F0} frameMs={(_waitingFrames > 0 ? _waitingMs / _waitingFrames : 0):F2} frameMsWorst={_waitingWorstMs:F1} sliceMs={PastGroundBudget.WaitingFrameMs:F0}");
            _waitingSince = float.NaN;
        }

        /* The bodies that grounds are kept on, for what else is drawn with them. */
        public int Count => _shares.Count;
        public CelestialBody BodyAt(int i) => _shares.BodyAt(i);

        public void Dispose()
        {
            _shares.Clear();
            _followers.Clear();
        }

        /* The ground under `cam` at `shown`, or the ground it is coming to. */
        /* `refused` when the camera needs ground and every one there may be is taken by others. */
        private PastGround GroundFor(KerbcastCamera cam, double shown, double now, uint epoch, int frame, float realNow, out bool refused)
        {
            refused = false;
            if (!_followers.TryGetValue(cam.FlightId, out var f)) _followers[cam.FlightId] = f = new Follower();
            f.WatchedAt = realNow;
            bool ended = !double.IsNaN(cam.PartEndUt);
            /*
             * Shown past its part's end, the camera draws nothing and stands
             * nowhere. Leading a ground then would aim it at the start of the
             * path instead, so cameras still drawing at the end would find it
             * gone and start another for the same place.
             */
            if (ended && shown >= cam.PartEndUt) return null;
            double end = ended ? Math.Min(now, cam.PartEndUt) : now;
            bool here = cam.TryGroundLens(shown, now, out var body, out var lens);
            bool read = f.Path.Due(shown, end, ended, epoch) || (here && body != f.On);
            if (read) Read(f, cam, shown, end, now, epoch);
            if (f.On == null) return null;
            if (!here) lens = f.Lenses[0];
            var ground = _shares.Take(cam.FlightId, cam.GroundKey, f.On, new DVec3(lens.x, lens.y, lens.z), f.On.Radius, frame, realNow,
                out bool leads, out bool began);
            if (ground != null && leads && (read || began)) ground.Prepare(f.On, f.Lenses, f.Count);
            if (ground != null && leads && here && body == f.On) ground.Lead(f.On, lens);
            refused = ground == null;
            return ground;
        }

        private void Read(Follower f, KerbcastCamera cam, double shown, double end, double now, uint epoch)
        {
            CelestialBody on = null;
            f.Count = f.Path.Read(shown, end, epoch, ut =>
            {
                /* One body at a time: the first the path comes near. */
                if (!cam.TryGroundLens(ut, now, out var body, out var lens) || (on != null && body != on)) return null;
                on = body;
                return new DVec3(lens.x, lens.y, lens.z);
            }, () => on.Radius, _points);
            f.On = on;
            for (int i = 0; i < f.Count; i++) f.Lenses[i] = new Vector3d(_points[i].X, _points[i].Y, _points[i].Z);
        }
    }
}
