using System;

namespace Kerbcast
{
    /*
     * Everything a part camera takes from its part, as plain values taken
     * while the part was alive, so the camera can stand in for itself once
     * the part is gone and in the scenes after. It holds no game object and
     * no world pose: an explosion turns a part before the game says it died.
     * Pan limits are looked up again by PartName.
     */
    internal sealed class KeptMountData
    {
        public uint PartPersistentId;
        public uint PartFlightId;
        public string PartName;
        public string PartTitle;
        public string CameraName;
        /* The craft's name when the camera was built, which its manifest carries. */
        public string VesselDisplayName;

        /* The craft the part was last seen on. */
        public uint CraftPersistentId;
        public Guid CraftId;

        public string CameraTransformName;
        public DVec3 CameraPosition;
        public DVec3 CameraForward;
        public DVec3 CameraUp;

        public float DefaultFieldOfView;
        public float NearClip;
        public int FilterMode;
        public bool HasZoom;
        public float FovMin;
        public float FovMax;

        public MountChain Chain;

        /* The lens at rest, in metres from the part's origin along its axes: where a joint turns it, it stays within the
           part. False when the part has no transform by the camera's name, where no camera could be built either. */
        public bool TryLensInPart(out DVec3 lens)
        {
            lens = default;
            int node = 0;
            if (!string.IsNullOrEmpty(CameraTransformName) && !Chain.TryFind(CameraTransformName, out node)) return false;
            lens = Chain.PointInPart(node, CameraPosition);
            return true;
        }
    }
}
