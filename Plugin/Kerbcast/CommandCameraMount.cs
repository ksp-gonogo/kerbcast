using UnityEngine;

namespace Kerbcast
{
    /* ICameraMountSource for a camera standing on a body's surface rather than
       on a part. The near and far layers parent to an anchor GameObject that
       CommandCameraRig moves and turns every rendered tick; it is never
       parented to the body, because the rig recomputes its world position from
       lat/lon/alt each tick and that already absorbs floating-origin shifts. */
    internal sealed class CommandCameraMount : ICameraMountSource
    {
        private readonly GameObject _anchor;
        private readonly float _defaultFov;
        private string _name;
        private string _group;

        /* Set again only by a camera network's cut; everything that reads the site reads it fresh. */
        public CommandCameraSite Site { get; set; }

        /* The lens's narrowest field now, in degrees: it follows the Tracking Station level and the optics setting. */
        public System.Func<double> FovMinSource { get; }

        /* The field the camera opens on instead of the default, NaN for none: read when the camera is built, before its first manifest goes out. */
        public float StartFov { get; }

        /* `name` replaces the feed name the site would give it, and `group` the site's name clients group it under. */
        public CommandCameraMount(CommandCameraSite site, uint flightId, float defaultFov, System.Func<double> fovMin,
            string name = null, string group = null, float startFov = float.NaN)
        {
            Site = site;
            FovMinSource = fovMin;
            _name = name;
            _group = group;
            _defaultFov = defaultFov;
            StartFov = startFov;
            _anchor = new GameObject($"Kerbcast_{flightId}_CommandAnchor");
        }

        /* A camera network's rename: its name is both the feed's and the group's. */
        public void Rename(string name) => _name = _group = name;

        public Transform PartTransform => _anchor != null ? _anchor.transform : null;
        public Transform FindModelTransform(string name) => null;
        public string CameraTransformName => null;
        public Vector3 CameraPosition => Vector3.zero;
        public Vector3 CameraForward => Vector3.forward;
        public Vector3 CameraUp => Vector3.up;

        public float DefaultFieldOfView => _defaultFov;
        /* Nothing stands within a metre of the lens, and a larger near plane
           buys the near layer depth precision. */
        public float NearClip => 1f;
        public int FilterMode => 0;

        public IZoomCapability Zoom => null;
        public IPanCapability Pan => null;

        /* The tracked craft. Followed live, so the feed survives vessel switches.
           Null while the flight scene unloads, when FlightGlobals is already gone. */
        public Vessel Vessel => FlightGlobals.fetch != null ? FlightGlobals.ActiveVessel : null;

        public string PartName => "kerbcast.commandCamera";
        public string PartTitle => "Command camera";
        public string CameraName => !string.IsNullOrEmpty(_name) ? _name
            : !Site.IsLaunchSite ? $"{Site.DisplayName} tracking"
            : Site.NodeName == "LaunchPad" ? "Launchpad camera"
            : $"{Site.DisplayName} camera";
        /* A command camera has no owning craft; the station's name is the stable
           label clients group and key it by. A camera network's is its own
           name, which a cut does not change. */
        public string VesselDisplayName => !string.IsNullOrEmpty(_group) ? _group : Site.DisplayName;

        public bool IsAlive => _anchor != null && Site.Body != null;
        public bool OwnsPart(Part part) => false;
        public Part OwningPart => null;

        public void DestroyAnchor()
        {
            if (_anchor != null) Object.Destroy(_anchor);
        }
    }
}
