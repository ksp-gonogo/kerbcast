using System;
using System.Globalization;
using Kerbcast.Api;
using UnityEngine;

namespace Kerbcast
{
    /*
     * A part camera showing the instant its lock holder asked for
     * (ShownTimes). It keeps nothing of that itself: the clock, the last
     * instant drawn and the restart counter are the scene's, by wire id, so a
     * camera built again after a switch of craft carries on where the one
     * before it stopped, and its very first frame can already be a recorded
     * one.
     */
    internal sealed partial class KerbcastCamera
    {
        /* How the camera was aimed at an instant. */
        private struct ShownAim
        {
            public float Yaw, Pitch, FovDeg;
        }

        private uint _partFlightId;
        /* The part's persistentId and that of the last craft it was on, kept so that a past frame reads no live part or craft. */
        private uint _partPid, _craftPid;
        /* The camera on its part at rest: metres and rotation in the part's axes. */
        private Vector3 _neutralOffset;
        private Quaternion _neutralTurn = Quaternion.identity;
        private LayerCamRotator _scaledRot, _galaxyRot;
        private PastLayers _pastLayers;
        private Quaternion _pastLook;
        private bool _posed;

        /* Where the lens stands in its body's own axes, for a frame that needs ground. */
        private Vector3d _groundLens;
        /* The PastGroundMath.HeightBand the lens was last logged in, -1 for none. */
        private int _heightBand = -1;
        /* The body's sphere, left out while its real ground covers all of it a lens this low can see; null otherwise. */
        private Renderer _coveredSphere;

        /*
         * The body's sphere above that height, which the ground fades into
         * as stock's terrain does, with its fade property and the value
         * stock's fader gives it for the lens's height.
         */
        private struct SphereBehind
        {
            public Renderer Renderer;
            public int Id;
            public float Value;
        }
        private SphereBehind _sphereBehind;

        /* Game seconds a recorded picture may stand in for later instants while their ground is built. A pause holds it as long as it lasts, since no time passes. */
        private const double HoldForGroundS = 5;
        /* The last recorded picture, still in the capture target, with what it was sent with; false once anything else has been drawn there. */
        private bool _holdable;
        private FrameMeta _heldMeta;
        private double _heldUt = double.NaN;
        private uint _heldRestarts;
        private bool _holding;
        /* Why the ground was last not ready, for the log. */
        private string _groundWhy;
        /* The ground was there to be drawn but not yet built enough, as the last placed instant found it. */
        private bool _groundBuilding;

        /*
         * The last frame sent was black for want of ground still being built,
         * with no earlier picture to hold: PastGrounds builds faster while so.
         */
        internal bool WaitsForGround { get; private set; }

        /* The run whose first picture is still to be sent, for the log: its restart counter, when it was first asked for, and its black frames so far. */
        private uint _runRestarts;
        private bool _runKnown, _runDrawn;
        private float _runSince;
        private int _runBlack;

        /* Draws ground with a recorded instant's craft; null for none. Its owner disposes it. */
        internal IPastGround PastGround { get; set; }

        private void NoteIds()
        {
            var v = Mount.Vessel;
            if (v != null) _craftPid = v.persistentId;
        }

        /* Called as the cameras are built. A jointed head may still be turned by the camera before this one, so a past pose on a joint is always read through PoseFor. */
        private void NoteNeutralPose(Transform near)
        {
            var part = Mount.PartTransform;
            if (part == null) return;
            var back = Quaternion.Inverse(part.rotation);
            _neutralOffset = back * (near.position - part.position);
            _neutralTurn = back * near.rotation;
        }

        /*
         * The aim on record for `ut`; false when there is none. Everything
         * that shows a past aim, the picture and its metadata alike, asks
         * through here.
         */
        private bool TryRecordedAim(double ut, out ShownAim aim)
        {
            aim = default;
            if (!LightHistoryHost.History.Aims.TryAimAt(FlightId, ut, out var recorded)) return false;
            aim = new ShownAim { Yaw = recorded.Yaw, Pitch = recorded.Pitch, FovDeg = recorded.Fov };
            return true;
        }

        private ShownAim PresentAim => new ShownAim { Yaw = _panYawCurrent, Pitch = _panPitchCurrent, FovDeg = Fov };

        /* How the camera was aimed at `ut`: as it is aimed now when nothing is on record. */
        private ShownAim AimAtInstant(double ut) => TryRecordedAim(ut, out var aim) ? aim : PresentAim;

        /* The camera on its part for `aim`: every id and length a past frame is placed from, none of it read from the mount later. */
        private PicturePass.PartLens OnPart(in ShownAim aim)
        {
            Vector3 offset = _neutralOffset;
            Quaternion turn = _neutralTurn;
            if (_pan != null && (_pan.YawJoint != null || aim.Yaw != 0f || aim.Pitch != 0f)) PoseFor(aim, ref offset, ref turn);
            return new PicturePass.PartLens { FlightId = FlightId, PartPid = _partPid, CraftPid = _craftPid, Offset = offset, Turn = turn };
        }

        /* Turns the head to `aim`, reads where that leaves the camera on its part, and turns it back before anything can draw it. */
        private void PoseFor(in ShownAim aim, ref Vector3 offset, ref Quaternion turn)
        {
            if (_pan.YawJoint == null)
            {
                turn = _neutralTurn * Quaternion.Euler(-aim.Pitch, aim.Yaw, 0f);
                return;
            }
            var part = Mount.PartTransform;
            if (part == null || _nearCam == null) return;
            var near = _nearCam.transform;
            try
            {
                _pan.Steer(aim.Yaw, aim.Pitch);
                var back = Quaternion.Inverse(part.rotation);
                offset = back * (near.position - part.position);
                turn = back * near.rotation;
            }
            finally { _pan.Steer(_panYawCurrent, _panPitchCurrent); }
        }

        /* ICommand.DrawableAt for a part camera: PlacePast's own judgement. Ground that can be had counts as there, built or not; ground this camera was refused, because others hold every one there may be, does not. */
        internal UndrawnReason DrawableAt(double ut, double now)
        {
            var reason = Picture.DrawableAt(OnPart(AimAtInstant(ut)), ut, now, out var groundOn);
            return groundOn != null && (GroundRefused || Kerbcast.PastGround.WhyNone(groundOn) != null) ? UndrawnReason.NearTerrain : reason;
        }

        /* This camera needed ground when last tended and every one there may be was held by others. */
        internal bool GroundRefused { get; set; }

        /* Whose recorded path the camera's ground follows. */
        internal uint GroundKey => _craftPid;

        /* Where the camera stood at `ut` in its body's axes, when that instant's picture needs ground. As it is aimed now: a head's few centimetres change no ground. */
        internal bool TryGroundLens(double ut, double now, out CelestialBody body, out Vector3d lens) =>
            Picture.TryGroundLens(OnPart(PresentAim), ut, now, out body, out lens);

        /* What this camera does with a capture now. One in a scene with no authority shows the present, and a rig's camera is never withheld. */
        private ShownFrame NextShown()
        {
            double now = Planetarium.fetch != null ? Planetarium.GetUniversalTime() : double.NaN;
            var auth = KerbcastCore.Instance?.CommandAuthority;
            return auth == null || double.IsNaN(now)
                ? new ShownFrame { Step = ShownStep.Present, Ut = now }
                : auth.ShownTimes.Next(FlightId, now, Withholds(auth));
        }

        /* Whether this camera has been told to show something other than the present since a frame of it was rendered. */
        private bool PresentRefused()
        {
            var auth = KerbcastCore.Instance?.CommandAuthority;
            return auth != null && Planetarium.fetch != null
                && auth.ShownTimes.RefusesPresent(FlightId, Planetarium.GetUniversalTime(), Withholds(auth));
        }

        /* WithholdUnordered, which a command camera's feed does not take: it shows the present until told otherwise. */
        private bool Withholds(CommandAuthority auth) => Rig == null && auth.WithholdsUnordered;

        private void NoteSent(in ShownFrame shown)
        {
            if (!double.IsNaN(shown.Ut)) KerbcastCore.Instance?.CommandAuthority?.ShownTimes.Sent(FlightId, shown);
        }

        private FrameShown ShownMeta(in ShownFrame shown, UndrawnReason undrawn)
        {
            var meta = FrameShown.Plain;
            meta.FromRecord = shown.FromRecord;
            meta.Undrawn = undrawn;
            meta.Restarts = shown.Restarts;
            /* A black frame was drawn with no aim, and a rig's aim is in its own state. */
            if (!SupportsPan || undrawn != UndrawnReason.None || Rig != null) return meta;
            var aim = shown.Step == ShownStep.Present ? PresentAim : AimAtInstant(shown.Ut);
            meta.PanYaw = aim.Yaw;
            meta.PanPitch = aim.Pitch;
            return meta;
        }

        /* A black frame for an instant that cannot be drawn, or for a camera nothing has been ordered of. */
        private void PublishUndrawn(in ShownFrame shown, UndrawnReason reason)
        {
            PublishBlack(_anchors.BuildShown(this, 0f, shown.Ut, 0, ShownMeta(shown, reason)));
            NoteSent(shown);
        }

        /*
         * Places this camera where it was at `ut` and lights the scene as it
         * was lit there, until EndPast, which undoes however much of this ran.
         * The live near and far cameras stay on their part. Anything but None
         * draws nothing.
         */
        private UndrawnReason BeginPast(double ut)
        {
            _groundBuilding = false;
            if (_nearCam == null || _partPid == 0) return UndrawnReason.Unknown;
            var aim = AimAtInstant(ut);
            var reason = Picture.PlacePast(OnPart(aim), ut, Planetarium.GetUniversalTime());
            if (reason != UndrawnReason.None) return reason;
            if (!GroundReady()) return UndrawnReason.NearTerrain;
            if (_pastLayers == null) _pastLayers = new PastLayers(FlightId);
            if (!_pastLayers.PickLayer()) return UndrawnReason.Unknown;
            if (!Picture.TryDrawnSun(out var sun)) return UndrawnReason.NoRecord;
            _posed = true;
            _pastLook = ToUnity(Picture.LensLook);
            ShowFov(aim.FovDeg);
            _scaledRot?.Pose(Picture.LensPoint, _pastLook);
            /* The stars stand still while the picture is turned with its body, so their camera turns back. */
            _galaxyRot?.Pose(default, ToUnity((Picture.PastBodyTurn.Conjugate * Picture.LensLook).Normalized));
            PastLight.Hold(Picture.LensPoint, Picture.LensBody, sun);
            SayHeight(ut);
            return UndrawnReason.None;
        }

        /*
         * A log line as the lens passes each of PastGroundMath.HeightMarksM
         * over the ground, with the Sun's height there: the size of the
         * craft's own shadow and how sharp the ground is depend on both, so a
         * close-up picture is read against them.
         */
        private void SayHeight(double ut)
        {
            double height = Picture.NeedsGround && PastGround != null ? PastGround.HeightOver(Picture.LensBody, _groundLens) : double.NaN;
            int band = PastGroundMath.HeightBand(height);
            if (band == _heightBand) return;
            _heightBand = band;
            if (band < 0) return;
            double sunUp = PastLight.SunUp;
            var top = PastGroundMath.HeightMarksM[PastGroundMath.HeightMarksM.Length - 1];
            string shown = double.IsInfinity(height) ? $"over{top.ToString("F0", CultureInfo.InvariantCulture)}" : height.ToString("F1", CultureInfo.InvariantCulture);
            string sunElev = double.IsNaN(sunUp) ? "none" : (Math.Asin(Math.Max(-1, Math.Min(1, sunUp))) * 180 / Math.PI).ToString("F1", CultureInfo.InvariantCulture);
            Debug.Log($"[Kerbcast][GROUND] cam={FlightId} event=past-lens-height shownUt={ut.ToString("F2", CultureInfo.InvariantCulture)} "
                + $"body={Picture.LensBody.bodyName} heightM={shown} sunElevDeg={sunElev}");
        }

        /*
         * A frame went out. A recorded one stays in the capture target, so it
         * can be sent again while the ground for the instants after it is built.
         */
        private void Drew(bool past, in ShownFrame shown, in FrameMeta meta)
        {
            _holdable = past;
            if (!past) return;
            _heldMeta = meta;
            _heldUt = shown.Ut;
            _heldRestarts = shown.Restarts;
            if (_holding) Debug.Log($"[Kerbcast][PICTURE] cam={FlightId} event=ground-ready shownUt={shown.Ut.ToString("F2", CultureInfo.InvariantCulture)}");
            _holding = false;
            if (_runKnown && !_runDrawn && shown.Restarts == _runRestarts)
                Debug.Log($"[Kerbcast][PICTURE] cam={FlightId} event=first-picture restarts={shown.Restarts} "
                    + $"afterMs={((Time.realtimeSinceStartup - _runSince) * 1000).ToString("F0", CultureInfo.InvariantCulture)} blackFrames={_runBlack} "
                    + $"shownUt={shown.Ut.ToString("F2", CultureInfo.InvariantCulture)}");
            _runDrawn = true;
        }

        /* Notes a recorded instant asked for, starting a new run's count when its restart counter moves on. */
        private void NoteRun(in ShownFrame shown)
        {
            if (_runKnown && shown.Restarts == _runRestarts) return;
            _runKnown = true;
            _runRestarts = shown.Restarts;
            _runSince = Time.realtimeSinceStartup;
            _runDrawn = false;
            _runBlack = 0;
        }

        /* After a recorded instant was tried: whether it went out black for want of ground still being built, with nothing held. */
        private void NoteGroundWait(UndrawnReason undrawn, bool held)
        {
            WaitsForGround = undrawn == UndrawnReason.NearTerrain && !held && _groundBuilding;
            if (undrawn != UndrawnReason.None && !held) _runBlack++;
        }

        /*
         * Sends the last recorded picture again, under its own stamp, while
         * the ground `shown` needs is still being built, rather than black.
         * Only within HoldForGroundS of game time after it and in the same
         * run, so a picture never stands in for long. False when it cannot.
         */
        private bool HoldForGround(in ShownFrame shown)
        {
            if (!_holdable || shown.Restarts != _heldRestarts || !(shown.Ut >= _heldUt) || shown.Ut - _heldUt > HoldForGroundS) return false;
            if (!_holding)
                Debug.Log($"[Kerbcast][PICTURE] cam={FlightId} event=held-for-ground shownUt={shown.Ut.ToString("F2", CultureInfo.InvariantCulture)} "
                    + $"heldUt={_heldUt.ToString("F2", CultureInfo.InvariantCulture)} why={_groundWhy ?? "unknown"} paused={(Time.timeScale == 0f ? "yes" : "no")}");
            _holding = true;
            _capture.Publish(KerbcastCore.FrameClockMs, _captureBlit, _heldMeta);
            return true;
        }

        /* Whether the ground the placed instant needs can be drawn, with the buildings on it. The sphere under it cannot stand in: real ground can be kilometres above it. */
        private bool GroundReady()
        {
            _coveredSphere = null;
            _sphereBehind = default;
            if (!Picture.NeedsGround) return true;
            var body = Picture.LensBody;
            if (PastGround == null || body.bodyTransform == null)
            {
                _groundWhy = GroundRefused ? "refused" : "none";
                return false;
            }
            _groundLens = PicturePass.InBody(body, Picture.LensPoint - new DVec3(body.position.x, body.position.y, body.position.z));
            _groundWhy = PastGround.Ready(body, _groundLens);
            if (_groundWhy != null)
            {
                _groundBuilding = true;
                return false;
            }
            if (KerbcastCore.Instance?.PastSites?.Settled(body) == false)
            {
                _groundWhy = "sites";
                return false;
            }
            var fader = body.scaledBody != null ? body.scaledBody.GetComponent<ScaledSpaceFader>() : null;
            if (fader != null && Picture.PastAltitudeM <= SphereFrom(fader)) _coveredSphere = body.scaledBody.GetComponent<Renderer>();
            else if (fader != null && !string.IsNullOrEmpty(fader.floatName))
                _sphereBehind = new SphereBehind
                {
                    Renderer = body.scaledBody.GetComponent<Renderer>(),
                    Id = Shader.PropertyToID(fader.floatName),
                    Value = (float)AerialFog.PlanetFade(Picture.PastAltitudeM, fader.fadeStart, fader.fadeEnd, 0f, 1f,
                        fader.highQualityShaderFadeStart, fader.highQualityShaderFadeEnd, GameSettings.TERRAIN_SHADER_QUALITY),
                };
            return true;
        }

        /* The altitude up to which stock shows a body's ground alone, as ScaledSpaceFader works it out. */
        private static double SphereFrom(ScaledSpaceFader fader) =>
            fader.highQualityShaderFadeStart > 0f && GameSettings.TERRAIN_SHADER_QUALITY >= 2 ? fader.highQualityShaderFadeStart : fader.fadeStart;

        /* With the layers they copy: a mod bound to one of theirs is told while its host still stands. */
        private void DropPastLayers()
        {
            _pastLayers?.Dispose();
            _pastLayers = null;
        }

        private void EndPast()
        {
            _coveredSphere = null;
            _sphereBehind = default;
            try { PastLight.Release(); }
            finally
            {
                if (_posed)
                {
                    _posed = false;
                    ShowFov(Fov);
                    _scaledRot?.Unpose();
                    _galaxyRot?.Unpose();
                }
                Picture.EndPast();
            }
        }

        /*
         * The near and far layers of a recorded instant, by cameras of their
         * own (PastLayers): the lens is Unity's origin, and nothing of the
         * live scene is on the layer they see.
         */
        private void RenderPastLocal()
        {
            long t0 = _telemetry ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                long begun = System.Diagnostics.Stopwatch.GetTimestamp();
                _pastLayers.Begin(_nearCam, _farCam, _pastLook, Picture.LensBody, Picture.PastAltitudeM, Picture.NeedsGround, _integrationHost);
                if (_telemetry) Telemetry.PastLayersBegin.Record(Telemetry.Ms(System.Diagnostics.Stopwatch.GetTimestamp() - t0));
                long shown = Spent(CostPart.Layers, begun);
                Picture.BeforePastLayers(_pastLayers.Layer);
                long grounded = Spent(CostPart.Show, shown);
                PlaceGround(_pastLayers.Layer);
                long rendering = Spent(CostPart.GroundDraw, grounded);
                if ((_layers & CameraLayers.Far) != 0) _pastLayers.RenderFar();
                if ((_layers & CameraLayers.Near) != 0) _pastLayers.RenderNear();
                Spent(CostPart.Render, rendering);
            }
            finally
            {
                try
                {
                    try { PastGround?.Hide(); }
                    finally { KerbcastCore.Instance?.PastSites?.Hide(); }
                }
                finally
                {
                    long t1 = _telemetry ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    _pastLayers.End();
                    if (_telemetry) Telemetry.PastLayersEnd.Record(Telemetry.Ms(System.Diagnostics.Stopwatch.GetTimestamp() - t1));
                }
            }
            if (_telemetry)
                _phaseTimings.Record(RenderPhase.Near, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * _msPerTick);
        }

        /* Ground from the same origin as the craft: the lens, in the body's own axes, on the body as it stands now. The buildings on it stand where they do now in those axes. */
        private void PlaceGround(int layer)
        {
            if (!Picture.NeedsGround) return;
            var body = Picture.LensBody;
            var turn = body.bodyTransform.rotation;
            if (PastGround.Place(body, _groundLens, _groundLens, Vector3.zero, turn, layer) != null) return;
            var sites = KerbcastCore.Instance?.PastSites;
            if (sites == null) return;
            var rt = Picture.Target ?? _nearCam.targetTexture;
            int rows = rt != null ? rt.height : _nearCam.pixelHeight;
            float aspect = rt != null && rt.height > 0 ? (float)rt.width / rt.height : _nearCam.aspect;
            float far = _farCam != null ? _farCam.farClipPlane : _nearCam.farClipPlane;
            int seen = _nearCam.cullingMask | (_farCam != null ? _farCam.cullingMask : 0);
            sites.Show(body, _groundLens, turn, _pastLook, _nearCam.fieldOfView, aspect, rows, far, layer, seen);
        }

        /* Adds the time since `since` to this scene's first-picture cost, and returns now. */
        private static long Spent(CostPart part, long since)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            KerbcastCore.Instance?.PictureCost.Add(part, (now - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            return now;
        }

        private static Quaternion ToUnity(DQuat q) => new Quaternion((float)q.X, (float)q.Y, (float)q.Z, (float)q.W);

        private void ShowFov(float fov)
        {
            _nearCam.fieldOfView = fov;
            if (_scaledCam != null) _scaledCam.fieldOfView = fov;
            if (_galaxyCam != null) _galaxyCam.fieldOfView = fov;
            if (_farCam != null) _farCam.fieldOfView = fov;
        }

        private Color? PastGalaxyTint()
        {
            Picture.Axes(_nearCam, out var ahead, out _);
            return GalaxyForLens.TintAt(Picture.LensBody, Picture.LensPoint, PastLight.SunCentre, !PastLight.SunHidden,
                ahead, _nearCam.fieldOfView, out _);
        }
    }
}
