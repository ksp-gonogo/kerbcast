using System;
using System.Globalization;
using System.Text;
using Kerbcast.Api;
using UnityEngine;

namespace Kerbcast
{
    /*
     * A kerbal camera told to show an earlier instant (ShownTimes), and one
     * kept after its kerbal left the scene. For an instant the record has its
     * kerbal in a seat it sends a still portrait of the kerbal (CrewStills),
     * stamped with that instant and marked as a still; otherwise black with
     * the reason. The clock is the scene's, by wire id, as for part cameras.
     */
    internal sealed partial class KerbalFaceCamera
    {
        /* Frames a second while the camera sends a still or a black frame in place of a moving picture: nothing in them moves. */
        private const float StandInFps = 2f;
        /* Frames a newly spawned kerbal is given to settle before its portrait is taken. */
        private const int StillSettleFrames = 3;
        /* Real seconds before a portrait that could not be taken is tried again. */
        private const float StillRetryS = 5f;

        private bool _standIn;
        /* The kerbal's persistentID as last seen on the roster, kept for when it is no longer there. */
        private uint _kerbalPid;
        private bool _kept;
        private double _keptEndUt = double.NaN;
        /* The last instant the kerbal was found in a seat or on EVA in the scene, NaN before. */
        private double _lastLiveUt = double.NaN;

        private Kerbal _stillRef;
        private int _stillFrames;
        private bool _stillTried;
        private float _stillRetryAt;

        private readonly StringBuilder _metaSb = new StringBuilder(128);
        private byte[] _metaBuf;

        /* Kept after its kerbal left the scene, went out of reach or died (KeptCameras). */
        internal bool IsKept => _kept;
        /* When the kerbal was last found, for a kept camera; NaN while it is not kept. */
        internal double EndUt => _kept ? _keptEndUt : double.NaN;
        internal string KerbalName => _kerbalName;
        internal string CameraName => _cachedCameraName;

        internal uint KerbalPersistentId
        {
            get
            {
                if (_pcm != null) _kerbalPid = _pcm.persistentID;
                return _kerbalPid;
            }
        }

        /*
         * The persistentId of the craft the kerbal is in as this camera shows
         * it, 0 for none: at the instant its clock gives, from the record,
         * while that is earlier than the present; the record's present for a
         * kept camera given none; the kerbal's craft now otherwise. 0 while
         * it is withheld, as it then stands for no instant.
         */
        internal uint ShownCraft()
        {
            if (Planetarium.fetch == null) return 0;
            double now = Planetarium.GetUniversalTime();
            var auth = KerbcastCore.Instance?.CommandAuthority;
            if (auth != null && auth.ShownTimes.TryShown(FlightId, now, out double ut))
            {
                LightHistoryHost.History.SeatAt(_kerbalName, ut, out uint then);
                return then;
            }
            if (auth != null && auth.ShownTimes.RefusesPresent(FlightId, now, auth.WithholdsUnordered)) return 0;
            if (_kept)
            {
                LightHistoryHost.History.SeatAt(_kerbalName, now, out uint craft);
                return craft;
            }
            var v = ResolveLocation(out _, out _) != CrewLocation.None ? Vessel : null;
            return v != null ? v.persistentId : 0u;
        }

        /* The instant the camera lost its kerbal, as KeptCameras dates a kept camera's end. */
        internal double LostAt(double nowUt) => double.IsNaN(_lastLiveUt) || _lastLiveUt > nowUt ? nowUt : _lastLiveUt;

        /* Goes on without its kerbal in the scene: the same ring, manifest and viewers. */
        internal void Keep(double endUt)
        {
            _kept = true;
            _keptEndUt = endUt;
            _evaNow = null;
            _stillRef = null;
        }

        /* Its kerbal is in the scene again: the live portrait comes back. */
        internal void Unkeep()
        {
            _kept = false;
            _keptEndUt = double.NaN;
        }

        /* What a store needs to build this camera again in another scene. */
        internal KeptCameraRecord KeepAs(double endUt) => new KeptCameraRecord
        {
            FlightId = FlightId,
            Kerbal = _kerbalName,
            CameraName = _cachedCameraName,
            VesselName = _cachedVesselName,
            CrewLocation = _crewLocation,
            KerbalPersistentId = KerbalPersistentId,
            PartEndUt = endUt,
        };

        /* What this camera does with a capture now. A scene with no authority shows the present. */
        private ShownFrame NextShown()
        {
            double now = Planetarium.fetch != null ? Planetarium.GetUniversalTime() : double.NaN;
            var auth = KerbcastCore.Instance?.CommandAuthority;
            return auth == null || double.IsNaN(now)
                ? new ShownFrame { Step = ShownStep.Present, Ut = now }
                : auth.ShownTimes.Next(FlightId, now, auth.WithholdsUnordered);
        }

        /* Whether this camera has been told to show something other than the present since a live frame of it was rendered. */
        private bool PresentRefused()
        {
            var auth = KerbcastCore.Instance?.CommandAuthority;
            return auth != null && Planetarium.fetch != null
                && auth.ShownTimes.RefusesPresent(FlightId, Planetarium.GetUniversalTime(), auth.WithholdsUnordered);
        }

        private void NoteSent(in ShownFrame shown)
        {
            if (!double.IsNaN(shown.Ut)) KerbcastCore.Instance?.CommandAuthority?.ShownTimes.Sent(FlightId, shown);
        }

        /* A live frame's metadata: its restart counter and where its kerbal is now. */
        private FrameMeta PresentMeta(in ShownFrame shown)
        {
            var meta = Meta(null, new FrameShown
            {
                Undrawn = UndrawnReason.None, Restarts = shown.Restarts, PanYaw = double.NaN, PanPitch = double.NaN, CrewLocation = _crewLocation,
            });
            meta.ShowsPresent = true;
            return meta;
        }

        /* Metadata stamped with `shownUt`, or with the render UT when null. Nothing in a still is at a distance, so its live bound is 0. */
        private FrameMeta Meta(double? shownUt, FrameShown shown)
        {
            var meta = new FrameMeta { ShownUt = shownUt, OwnLiveLightTimeS = shownUt.HasValue ? 0 : (double?)null };
            meta.Length = FrameMetaJson.Encode(double.NaN, null, null, _metaSb, ref _metaBuf, AnchorProjector.MetaSlotBytes, shown);
            meta.Json = meta.Length > 0 ? _metaBuf : null;
            return meta;
        }

        /* `location`: where the record has the kerbal at the instant, null when it says nothing or the frame stands for no instant. */
        private void PublishUndrawn(in ShownFrame shown, UndrawnReason reason, string location = null)
        {
            _standIn = true;
            ClearBlack(_capture.CaptureRt);
            _capture.Publish(KerbcastCore.FrameClockMs, (c, r) => Graphics.Blit(c, r), Meta(shown.Ut, ShownOf(shown, reason, still: false, location)));
            NoteSent(shown);
        }

        private static FrameShown ShownOf(in ShownFrame shown, UndrawnReason reason, bool still, string location) => new FrameShown
        {
            FromRecord = shown.FromRecord,
            Undrawn = reason,
            Restarts = shown.Restarts,
            PanYaw = double.NaN,
            PanPitch = double.NaN,
            Still = still,
            CrewLocation = location,
        };

        /* The still for instant `shown.Ut`, or black with why there is none. `past`: an earlier instant given through a clock. */
        private void PublishInstant(in ShownFrame shown, bool past)
        {
            var reason = ReasonAt(shown.Ut, past, out var still, out var seat, out uint craft);
            string location = seat == SeatAnswer.Seated ? "seat" : seat == SeatAnswer.NotSeated && craft != 0 ? "eva" : null;
            ShowCrewLocation(location);
            if (reason != UndrawnReason.None)
            {
                PublishUndrawn(shown, reason, location);
                return;
            }
            _standIn = true;
            _capture.Publish(KerbcastCore.FrameClockMs, (c, r) => Graphics.Blit(still, r), Meta(shown.Ut, ShownOf(shown, UndrawnReason.None, still: true, location)));
            NoteSent(shown);
        }

        private UndrawnReason ReasonAt(double ut, bool past, out RenderTexture still, out SeatAnswer seat, out uint craft)
        {
            seat = LightHistoryHost.History.SeatAt(_kerbalName, ut, out craft);
            still = seat == SeatAnswer.Seated ? CrewStills.Pick(_kerbalName, ut) : null;
            return CrewStillRules.Reason(!past || LightTime.LightSpeed.HasValue, seat, still != null);
        }

        /* ICommand.DrawableAt for a kerbal camera: the same judgement its frames are drawn by. */
        internal UndrawnReason DrawableAt(double ut, bool past) => ReasonAt(ut, past, out _, out _, out _);

        /*
         * Takes the kerbal's portrait once it has settled after spawning in
         * its seat, when none of its present look exists yet. The game spawns
         * a seated kerbal afresh, with a neutral face, each time its craft
         * becomes the one flown. Only while the history runs, so a player
         * with no mod asking for it pays nothing.
         */
        private void TendStill(CrewLocation loc)
        {
            var k = loc == CrewLocation.Seat ? _pcm?.KerbalRef : null;
            if (k == null)
            {
                _stillRef = null;
                return;
            }
            if (!ReferenceEquals(k, _stillRef))
            {
                _stillRef = k;
                _stillFrames = 0;
                _stillTried = false;
                _stillRetryAt = 0f;
            }
            if (_stillTried || ++_stillFrames < StillSettleFrames || Time.realtimeSinceStartup < _stillRetryAt
                || !LightHistoryHost.History.Active || Planetarium.fetch == null) return;
            _stillTried = true;
            string look = CrewStills.Look(_pcm);
            if (!CrewStills.Wants(_kerbalName, look)) return;
            var cam = _pcm.seat != null && _pcm.seat.portraitCamera != null ? _pcm.seat.portraitCamera : k.kerbalCam;
            try
            {
                double ut = Planetarium.GetUniversalTime();
                int hidden = CrewStills.Take(_kerbalName, look, k, cam, Vessel, ut, out int layers);
                if (hidden >= 0)
                    Debug.Log($"[Kerbcast] kerbal cam={FlightId} still portrait taken at UT {ut.ToString("F1", CultureInfo.InvariantCulture)}, "
                        + $"look {look}, layers 0x{layers:X}, {hidden} other renderer(s) hidden");
                else if (hidden != CrewStills.Full)
                {
                    Debug.LogWarning($"[Kerbcast] kerbal cam={FlightId} still portrait could not be taken, trying again in {StillRetryS:F0} s");
                    RetryStill();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Kerbcast] kerbal cam={FlightId} still portrait threw, trying again in {StillRetryS:F0} s: {ex.GetType().Name}: {ex.Message}");
                RetryStill();
            }
        }

        private void RetryStill()
        {
            _stillTried = false;
            _stillRetryAt = Time.realtimeSinceStartup + StillRetryS;
        }
    }
}
