using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * Which ground each watched camera draws, apart from Unity so it can be
     * tested. Ground is built round one place at a time, so cameras share one
     * only while they are close together over the same body, whichever craft
     * they are on: pieces of one that broke up stay close at the instant
     * shown. Cameras shown over different bodies, or at instants far apart,
     * get one each, up to MaxGrounds in all, past which a camera goes without
     * until another is given up. An idle one is only taken up again by its
     * own craft, which a viewer may be coming back to.
     */
    internal sealed class PastGroundShares<TBody, TGround> where TBody : class where TGround : class
    {
        /* Each can hold over 10 MB, and they take turns at one slice of time a frame. */
        public const int MaxGrounds = 4;
        /* Long enough for a viewer to change cameras and come back. */
        public const float DropAfterS = 5f;

        internal sealed class Share
        {
            public uint Craft;
            public TBody Body;
            /* Where its leading camera stands, in the body's own axes. */
            public DVec3 Lens;
            /* The camera whose path is built ahead for, and the last frame it was watched. */
            public uint Lead;
            public int LeadFrame;
            /* The last frame any camera used it, and when. */
            public int Frame;
            public float WatchedAt;
            public TGround Ground;
        }

        private readonly List<Share> _all = new List<Share>();
        private readonly Func<uint, TBody, TGround> _make;
        private readonly Action<TGround> _drop;

        public PastGroundShares(Func<uint, TBody, TGround> make, Action<TGround> drop)
        {
            _make = make;
            _drop = drop;
        }

        public int Count => _all.Count;
        public TGround this[int i] => _all[i].Ground;
        public TBody BodyAt(int i) => _all[i].Body;

        /*
         * The ground for `camera` of `craft`, watched this `frame` and
         * standing at `lens` over `body`, or null when there is none to
         * spare. A camera that leads one keeps it wherever it goes on that
         * body. `leads` is that its path is the one to build for, and `began`
         * that it was not until now.
         */
        public TGround Take(uint camera, uint craft, TBody body, DVec3 lens, double radiusM, int frame, float realNow, out bool leads, out bool began)
        {
            var share = Find(camera, craft, body, lens, radiusM, frame) ?? Make(craft, body, frame);
            leads = began = false;
            if (share == null) return null;
            if (share.Lead != camera && share.LeadFrame < frame - 1)
            {
                share.Lead = camera;
                began = true;
            }
            leads = share.Lead == camera;
            if (leads)
            {
                share.Lens = lens;
                share.LeadFrame = frame;
            }
            share.Frame = frame;
            share.WatchedAt = realNow;
            return share.Ground;
        }

        /* Gives up what nobody has watched for a while. */
        public void Expire(float realNow)
        {
            for (int i = _all.Count - 1; i >= 0; i--)
                if (realNow - _all[i].WatchedAt >= DropAfterS) DropAt(i);
        }

        public void Clear()
        {
            for (int i = _all.Count - 1; i >= 0; i--) DropAt(i);
        }

        private Share Find(uint camera, uint craft, TBody body, DVec3 lens, double radiusM, int frame)
        {
            Share near = null, idle = null;
            for (int i = 0; i < _all.Count; i++)
            {
                var s = _all[i];
                if (!ReferenceEquals(s.Body, body)) continue;
                if (s.Lead == camera && !Idle(s, frame)) return s;
                if (near == null && !PastGroundPath.Apart(s.Lens, lens, radiusM)) near = s;
                if (idle == null && s.Craft == craft && Idle(s, frame)) idle = s;
            }
            return near ?? idle;
        }

        private Share Make(uint craft, TBody body, int frame)
        {
            if (_all.Count >= MaxGrounds)
            {
                int oldest = -1;
                for (int i = 0; i < _all.Count; i++)
                    if (Idle(_all[i], frame) && (oldest < 0 || _all[i].WatchedAt < _all[oldest].WatchedAt)) oldest = i;
                if (oldest < 0) return null;
                DropAt(oldest);
            }
            var made = new Share { Craft = craft, Body = body, LeadFrame = int.MinValue, Ground = _make(craft, body) };
            _all.Add(made);
            return made;
        }

        /* Nobody used it last frame. This frame's other cameras may not have asked yet. */
        private static bool Idle(Share s, int frame) => s.Frame < frame - 1;

        private void DropAt(int i)
        {
            _drop(_all[i].Ground);
            _all.RemoveAt(i);
        }
    }
}
