using System;
using System.Collections.Generic;
using Kerbcast.Api;

namespace Kerbcast
{
    /* What a part, kerbal or command camera does with the capture it is about to make. */
    internal enum ShownStep
    {
        /* Draws the scene as it stands. */
        Present,
        /* Draws the recorded instant ShownFrame.Ut. */
        Draw,
        /* Sends no frame: the clock is behind the last instant drawn. */
        Hold,
        /* Sends black: the lock's holder wants nothing shown that it has not ordered. */
        Withhold,
    }

    /* One capture's instruction. */
    internal struct ShownFrame
    {
        public ShownStep Step;
        /* The instant the frame shows, its captureUt; the present for a withheld one. */
        public double Ut;
        /* The camera's restart counter, in every frame's metadata. */
        public uint Restarts;

        public bool FromRecord => Step == ShownStep.Draw;
    }

    /* Whether an id takes a shown time. */
    internal enum ShownCamera
    {
        None,
        Part,
        /* A kerbal camera, which shows a still portrait for an earlier instant. */
        Kerbal,
        /* A command camera or camera network, which solves its view at the earlier instant. */
        Command,
        /* Anything else, which shows only the present. */
        Other,
    }

    /*
     * Which instant each part, kerbal or command camera shows, by wire id rather than by camera,
     * so a camera disposed when the player switches craft and rebuilt on the
     * way back neither forgets its clock nor replays what it already drew.
     * The authority owns one per scene and clears it when the lock is taken
     * or released. Unity-free; main thread only.
     */
    internal sealed class ShownTimes
    {
        /* A clock this close to the present, in seconds, shows the present. */
        public const double PresentS = 1e-3;

        private sealed class Entry
        {
            public bool Told;
            /* Null while the camera is told to show the present. */
            public ShownTime Clock;
            /* The last instant drawn since the state was cleared or restarted; NaN before one. */
            public double Last = double.NaN;
            /* The latest stamp sent to viewers since the last restart, which a clear leaves alone. */
            public double Sent = double.NaN;
            public uint Restarts;
            /* The clock's site has had its turn: its instant came, or it could not show the craft. */
            public bool SiteOver;
        }

        private readonly Dictionary<uint, Entry> _cameras = new Dictionary<uint, Entry>();
        private readonly Func<uint> _epoch;
        private uint _atEpoch;
        /* Every restart in the scene takes the next number, so a camera's counter never shows one value for two runs. */
        private uint _restarts;

        /* `epoch` moves whenever game time jumps, after which no earlier instant holds a camera back. */
        public ShownTimes(Func<uint> epoch)
        {
            _epoch = epoch;
            _atEpoch = epoch();
        }

        /* ICommand.SetShownTime once Kerbcast is known to run: `camera` is what wears `id` now, `lightSpeed` whether one is set. A refused call changes nothing. */
        public ShownTimeResult Set(CommandLock commandLock, uint id, ShownCamera camera, bool lightSpeed, ShownTime shown, string owner, float realNow)
        {
            if (!commandLock.Holds(owner)) return ShownTimeResult.NotLockHolder;
            commandLock.Heartbeat(realNow);
            if (camera == ShownCamera.None) return ShownTimeResult.UnknownCamera;
            if (camera != ShownCamera.Part && camera != ShownCamera.Kerbal && camera != ShownCamera.Command) return ShownTimeResult.NotSupported;
            if (shown != null && !Valid(shown)) return ShownTimeResult.BadNumber;
            if (shown != null && !lightSpeed) return ShownTimeResult.NoLightSpeed;
            var e = Of(id);
            /* The same site sent again with no restart goes on as it was, over or not. */
            if (shown == null || shown.Restart || e.Clock == null || e.Clock.SiteKey != shown.SiteKey || !e.Clock.SiteUntilUt.Equals(shown.SiteUntilUt))
                e.SiteOver = false;
            e.Told = true;
            e.Clock = shown == null ? null : new ShownTime
            {
                AtUt = shown.AtUt, ShownUt = shown.ShownUt, Rate = shown.Rate, NotAfterUt = shown.NotAfterUt,
                SiteKey = shown.SiteKey, SiteUntilUt = shown.SiteUntilUt,
            };
            if (shown != null && shown.Restart) Restart(e);
            return ShownTimeResult.Ok;
        }

        public static bool Valid(ShownTime s) =>
            Vec3d.Finite(s.AtUt) && Vec3d.Finite(s.ShownUt) && Vec3d.Finite(s.Rate) && s.Rate >= 0
            && !double.IsNaN(s.NotAfterUt) && !double.IsNegativeInfinity(s.NotAfterUt)
            && (string.IsNullOrEmpty(s.SiteKey) || !double.IsNaN(s.SiteUntilUt));

        /* Whether camera `id` has been given an instant other than the present. */
        public bool HasClock(uint id) => _cameras.TryGetValue(id, out var e) && e.Told && e.Clock != null;

        /* The instant a clock shows at `now`; never after `now`, nor before the game's first moment. */
        public static double At(ShownTime s, double now) =>
            Math.Max(0, Math.Min(Math.Min(s.ShownUt + s.Rate * (now - s.AtUt), s.NotAfterUt), now));

        /* The recorded instant camera `id` is given at `now`, whether or not it would draw it. False while it shows the present. A read that changes nothing. */
        public bool TryShown(uint id, double now, out double ut)
        {
            ut = now;
            if (!HasClock(id)) return false;
            ut = At(_cameras[id].Clock, now);
            return ut < now - PresentS;
        }

        /* Camera `id`'s restart counter and its clock's rate, 1 with none, for a view that runs on from one instant to the next. A read that changes nothing. */
        public uint RestartsOf(uint id, out double rate)
        {
            rate = 1;
            if (!_cameras.TryGetValue(id, out var e)) return 0;
            if (e.Told && e.Clock != null) rate = e.Clock.Rate;
            return e.Restarts;
        }

        /* The site camera `id`'s clock asks to be seen from at the instant `shownUt`; null for none, and for good once that instant has come. */
        public string SiteAt(uint id, double shownUt)
        {
            if (!HasClock(id)) return null;
            var e = _cameras[id];
            if (e.SiteOver || string.IsNullOrEmpty(e.Clock.SiteKey)) return null;
            if (shownUt < e.Clock.SiteUntilUt) return e.Clock.SiteKey;
            e.SiteOver = true;
            return null;
        }

        /* The site camera `id`'s clock asks for cannot show the craft: it is not asked for again. */
        public void EndSite(uint id)
        {
            if (_cameras.TryGetValue(id, out var e)) e.SiteOver = true;
        }

        /* Whether camera `id` may show no frame of the present at `now`, so one still on its way is dropped. A read that changes nothing. */
        public bool RefusesPresent(uint id, double now, bool withhold)
        {
            if (!_cameras.TryGetValue(id, out var e) || !e.Told) return withhold;
            return e.Clock != null && At(e.Clock, now) < now - PresentS;
        }

        /* What camera `id` does with a capture at `now`. `withhold` is the holder's WithholdUnordered. */
        public ShownFrame Next(uint id, double now, bool withhold)
        {
            CheckEpoch();
            var e = Of(id);
            var frame = new ShownFrame { Ut = now, Step = ShownStep.Present };
            if (!e.Told && withhold) frame.Step = ShownStep.Withhold;
            else if (e.Told && e.Clock != null)
            {
                double shown = At(e.Clock, now);
                if (shown < now - PresentS)
                {
                    frame.Ut = shown;
                    frame.Step = shown < e.Last ? ShownStep.Hold : ShownStep.Draw;
                    /* Nothing holds it back, but its viewers have been sent a later stamp: a new run, so they must be told. */
                    if (frame.Step == ShownStep.Draw && shown < e.Sent) Restart(e);
                }
            }
            frame.Restarts = e.Restarts;
            return frame;
        }

        /* A frame went out. A withheld one drew no instant, so it holds nothing back. */
        public void Sent(uint id, ShownFrame frame)
        {
            if (frame.Step == ShownStep.Hold) return;
            var e = Of(id);
            e.Sent = frame.Ut;
            if (frame.Step != ShownStep.Withhold) e.Last = frame.Ut;
        }

        /* The lock was taken or released: no camera has been told anything. */
        public void Clear()
        {
            foreach (var e in _cameras.Values)
            {
                e.Told = false;
                e.Clock = null;
                e.Last = double.NaN;
                e.Restarts = 0;
                e.SiteOver = false;
            }
        }

        private void Restart(Entry e)
        {
            e.Last = double.NaN;
            e.Sent = double.NaN;
            e.Restarts = ++_restarts;
        }

        private void CheckEpoch()
        {
            uint now = _epoch();
            if (now == _atEpoch) return;
            _atEpoch = now;
            foreach (var e in _cameras.Values)
            {
                e.Last = double.NaN;
                e.Sent = double.NaN;
            }
        }

        private Entry Of(uint id)
        {
            if (!_cameras.TryGetValue(id, out var e)) _cameras[id] = e = new Entry();
            return e;
        }
    }
}
