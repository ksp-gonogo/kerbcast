using System;
using UnityEngine;
using HullcamVDS;

namespace Kerbcast
{
    /* ICameraMountSource backed by a Hullcam VDS module. Placement/identity/
       vessel reproduce exactly the reads KerbcastCamera made off the module.
       Zoom is a HullcamZoomCapability (or null); Pan is filled in Task 3. */
    public sealed class HullcamMountSource : ICameraMountSource
    {
        private readonly MuMechModuleHullCamera _cam;
        private readonly IZoomCapability _zoom;
        private readonly IPanCapability _pan;
        private readonly KeptMountData _kept;

        public HullcamMountSource(MuMechModuleHullCamera cam)
        {
            _cam = cam;
            var caps = PartCapabilities.ForPart(cam.part.partInfo?.name ?? "");
            _zoom = HullcamZoomCapability.TryCreate(cam, caps.FovMaxCap);
            _pan = HullcamPanCapability.TryCreate(this, caps);
            _pan?.ToRest();
            try { _kept = Capture(caps); }
            finally { _pan?.Steer(_pan.Yaw, _pan.Pitch); }
        }

        /*
         * What the camera needs to outlive its part, taken with the mesh at
         * rest when the camera was built. The craft is the last one the part
         * was seen on. Null when it could not be taken.
         */
        internal KeptMountData Kept
        {
            get
            {
                NoteCraft();
                return _kept;
            }
        }

        /* The craft the part is on, or was last seen on; 0 when it never was on one. */
        internal uint CraftPid => Kept?.CraftPersistentId ?? 0;

        /* The part as the game has it now, for KeptCameras.IsGone. */
        internal PartLife Life => new PartLife
        {
            MountAlive = IsAlive,
            PartDead = IsAlive && _cam.part.State == global::PartStates.DEAD,
            CraftDead = IsAlive && _cam.vessel.state == Vessel.State.DEAD,
        };

        /* What it takes to keep camera `flightId` past `endUt`, pointing as it does now. Null when the part could not be captured. */
        internal KeptCameraRecord KeepAs(uint flightId, double endUt, bool partSurvived, bool partDestroyed, float panYaw, float panPitch, float fov)
        {
            var mount = Kept;
            return mount == null ? null : new KeptCameraRecord
            {
                FlightId = flightId,
                Mount = mount,
                PartEndUt = endUt,
                PartSurvived = partSurvived,
                PartDestroyed = partDestroyed && !partSurvived,
                PanYaw = panYaw,
                PanPitch = panPitch,
                Fov = fov,
            };
        }

        /* To be called when the part is about to die, not only after: it may have no craft by then. */
        internal void NoteCraft() => NoteCraft(_kept);

        private void NoteCraft(KeptMountData data)
        {
            var craft = Vessel;
            if (data == null || craft == null) return;
            data.CraftPersistentId = craft.persistentId;
            data.CraftId = craft.id;
        }

        private KeptMountData Capture(PanCapability caps)
        {
            try
            {
                var data = new KeptMountData
                {
                    PartPersistentId = _cam.part.persistentId,
                    PartFlightId = _cam.part.flightID,
                    PartName = PartName,
                    PartTitle = PartTitle,
                    CameraName = CameraName,
                    VesselDisplayName = VesselDisplayName,
                    CameraTransformName = CameraTransformName,
                    CameraPosition = KeptMountSource.D(CameraPosition),
                    CameraForward = KeptMountSource.D(CameraForward),
                    CameraUp = KeptMountSource.D(CameraUp),
                    DefaultFieldOfView = DefaultFieldOfView,
                    NearClip = NearClip,
                    FilterMode = FilterMode,
                    HasZoom = _zoom != null,
                    FovMin = _zoom != null ? _zoom.FovMin : DefaultFieldOfView,
                    FovMax = _zoom != null ? _zoom.FovMax : DefaultFieldOfView,
                    Chain = KeptMountSource.ChainOf(this, CameraTransformName, caps.YawTransformName, caps.PitchTransformName, caps.YawBaseTransformName),
                };
                NoteCraft(data);
                return data;
            }
            catch (Exception ex)
            {
                /* The camera still works on its part; it just ends with it. */
                Debug.LogWarning($"[Kerbcast] '{PartName}' cannot be kept once its part is gone: {ex.Message}");
                return null;
            }
        }

        public Transform PartTransform => _cam.part.transform;
        public Transform FindModelTransform(string name) => _cam.part.FindModelTransform(name);
        public string CameraTransformName => _cam.cameraTransformName;
        public Vector3 CameraPosition => _cam.cameraPosition;
        public Vector3 CameraForward => _cam.cameraForward;
        public Vector3 CameraUp => _cam.cameraUp;

        public float DefaultFieldOfView => _cam.cameraFoV;
        public float NearClip => _cam.cameraClip;
        public int FilterMode => (int)_cam.cameraMode;

        public IZoomCapability Zoom => _zoom;
        public IPanCapability Pan => _pan;

        public Vessel Vessel => _cam != null ? _cam.vessel : null;

        public string PartName => _cam.part.partInfo?.name ?? "unknown";
        public string PartTitle => _cam.part.partInfo?.title ?? PartName;
        public string CameraName => string.IsNullOrEmpty(_cam.cameraName) ? PartTitle : _cam.cameraName;
        public string VesselDisplayName =>
            _cam.vessel?.GetDisplayName() ?? _cam.vessel?.vesselName ?? "<unknown>";

        public bool IsAlive => _cam != null && _cam.part != null && _cam.vessel != null;
        public bool OwnsPart(Part part) => _cam != null && _cam.part == part;
        public Part OwningPart => _cam != null ? _cam.part : null;
    }
}
