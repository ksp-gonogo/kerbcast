using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kerbcast
{
    /*
     * ICameraMountSource for a part camera whose part is gone. It stands on a
     * bare copy of the part's own transforms, built the first time something
     * asks for one, so pan and zoom work as they did on the part. The copy
     * stays where it is made: the picture is taken from where the record had
     * the part, with the copy only turning the head. There is no part and no
     * craft behind it, so Vessel and OwningPart are null.
     */
    internal sealed class KeptMountSource : ICameraMountSource
    {
        private readonly KeptMountData _data;
        private readonly KeptZoom _zoom;
        private IPanCapability _pan;
        private bool _panResolved;
        private Transform[] _transforms;
        private bool _disposed;

        public KeptMountSource(KeptMountData data, double partEndUt, bool partDestroyed)
        {
            _data = data;
            PartEndUt = partEndUt;
            PartDestroyed = partDestroyed;
            if (data.HasZoom) _zoom = new KeptZoom(data.FovMin, data.FovMax, data.DefaultFieldOfView);
        }

        public KeptMountData Data => _data;
        /* The last instant the part existed. */
        public double PartEndUt { get; }
        /* Whether Kerbcast saw it destroyed. */
        public bool PartDestroyed { get; }

        public Transform PartTransform => Skeleton()?[0];

        public Transform FindModelTransform(string name) =>
            _data.Chain.TryFind(name, out int node) ? Skeleton()?[node] : null;

        public string CameraTransformName => _data.CameraTransformName;
        public Vector3 CameraPosition => V(_data.CameraPosition);
        public Vector3 CameraForward => V(_data.CameraForward);
        public Vector3 CameraUp => V(_data.CameraUp);

        public float DefaultFieldOfView => _data.DefaultFieldOfView;
        public float NearClip => _data.NearClip;
        public int FilterMode => _data.FilterMode;

        public IZoomCapability Zoom => _zoom;

        /* Built with the skeleton at rest, as the part's own was with its mesh. */
        public IPanCapability Pan
        {
            get
            {
                if (_disposed || _panResolved) return _pan;
                _pan = HullcamPanCapability.TryCreate(this, PartCapabilities.ForPart(_data.PartName));
                _panResolved = true;
                return _pan;
            }
        }

        public Vessel Vessel => null;
        public string PartName => _data.PartName;
        public string PartTitle => _data.PartTitle;
        public string CameraName => _data.CameraName;
        public string VesselDisplayName => _data.VesselDisplayName;

        /* Until it is dropped: nothing in the game can end it. */
        public bool IsAlive => !_disposed;
        public bool OwnsPart(Part part) => false;
        public Part OwningPart => null;

        /* Puts every joint back as the part had it at rest, which is how a camera is fixed to one. */
        public void Rest()
        {
            var built = Skeleton();
            var nodes = _data.Chain.Nodes;
            for (int i = 0; built != null && i < built.Length; i++) Stand(built[i], nodes[i]);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_transforms != null && _transforms[0] != null) UnityEngine.Object.Destroy(_transforms[0].gameObject);
            _transforms = null;
        }

        private Transform[] Skeleton()
        {
            if (_disposed) return null;
            if (_transforms != null && _transforms[0] != null) return _transforms;
            var nodes = _data.Chain.Nodes;
            var built = new Transform[nodes.Count];
            for (int i = 0; i < built.Length; i++)
            {
                var n = nodes[i];
                var t = new GameObject(i == 0 ? $"Kerbcast_KeptPart_{_data.PartPersistentId}" : n.Name).transform;
                if (n.Parent >= 0) t.SetParent(built[n.Parent], worldPositionStays: false);
                Stand(t, n);
                built[i] = t;
            }
            _transforms = built;
            return built;
        }

        private static void Stand(Transform t, in ChainNode n)
        {
            t.localPosition = V(n.Position);
            t.localRotation = Q(n.Rotation);
            t.localScale = V(n.Scale);
        }

        internal static Vector3 V(DVec3 v) => new Vector3((float)v.X, (float)v.Y, (float)v.Z);
        private static Quaternion Q(DQuat q) => new Quaternion((float)q.X, (float)q.Y, (float)q.Z, (float)q.W);

        private sealed class KeptZoom : IZoomCapability
        {
            public KeptZoom(float min, float max, float fov)
            {
                FovMin = min;
                FovMax = max;
                Fov = fov;
            }

            public float FovMin { get; }
            public float FovMax { get; }
            public float Fov { get; private set; }
            public void SetFov(float fov) => Fov = fov;
        }

        /* A part's transforms as a chain, read while the part is alive and its joints are at rest. */
        internal static MountChain ChainOf(ICameraMountSource mount, params string[] names)
        {
            var targets = new List<KeyValuePair<string, Transform>>();
            foreach (var name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                var t = mount.FindModelTransform(name);
                if (t != null) targets.Add(new KeyValuePair<string, Transform>(name, t));
            }
            return MountChain.Of(mount.PartTransform, targets, new TransformReader(mount.PartTransform));
        }

        private readonly struct TransformReader : IChainReader<Transform>
        {
            private readonly Transform _part;

            public TransformReader(Transform part) { _part = part; }

            public bool TryParent(Transform node, out Transform parent)
            {
                parent = node.parent;
                return parent != null;
            }

            /* The part's own scale is taken whole: a part fixed to another's transform has parents of its own above it. */
            public ChainNode Read(Transform t) => new ChainNode
            {
                Name = t.name,
                Position = D(t.localPosition),
                Rotation = new DQuat(t.localRotation.x, t.localRotation.y, t.localRotation.z, t.localRotation.w),
                Scale = D(t == _part ? t.lossyScale : t.localScale),
            };
        }

        internal static DVec3 D(Vector3 v) => new DVec3(v.x, v.y, v.z);
    }
}
