using System;
using Kerbcast.Api;
using UnityEngine;

namespace Kerbcast
{
    /*
     * A part camera whose part is gone, kept because the lock's holder keeps
     * history: the same camera on the same ring, so its viewers see no change,
     * standing on what was taken of the part (KeptMountSource). It draws the
     * recorded instants it is given and is black otherwise. Its layers go with
     * the part and are built again only once there is an instant to draw.
     */
    internal sealed partial class KerbcastCamera
    {
        private static readonly string[] SourceCameras = { "Camera 00", "Camera ScaledSpace", "GalaxyCamera" };
        private const float LayerRetrySeconds = 1f;
        /* Built with whatever KSP cameras there are after this many tries. */
        private const int LayerTries = 15;

        private bool _layersWanted;
        private int _layerTries;
        private float _layersDueAt;

        internal bool IsKept => Mount is KeptMountSource;
        /* The last instant the camera's part existed, NaN while it does. */
        internal double PartEndUt => Mount is KeptMountSource kept ? kept.PartEndUt : double.NaN;
        /* Whether Kerbcast saw the part destroyed; false for one that ended some other way or by none known. */
        internal bool PartDestroyed => Mount is KeptMountSource kept && kept.PartDestroyed;
        internal KeptMountData KeptData => (Mount as KeptMountSource)?.Data;

        /* The part the camera is on; null for a command camera and for one already kept. */
        internal HullcamMountSource PartMount => Mount as HullcamMountSource;

        /* What the constructor reads off a live part, as it was taken. */
        private void NoteKept(KeptMountSource kept)
        {
            var data = kept.Data;
            _partFlightId = data.PartFlightId;
            _partPid = data.PartPersistentId;
            _craftPid = data.CraftPersistentId;
            /* Near enough to judge an instant by; the exact pose is noted with the layers. */
            if (data.TryLensInPart(out var lens)) _neutralOffset = KeptMountSource.V(lens);
        }

        /* The part is gone, or its wreck left behind: the camera goes on without it. The ring, the manifest and the viewers stay. */
        internal void SwapMount(KeptMountSource kept)
        {
            /* Told to the sidecar as well, which holds the mode for its viewers. */
            if (_trackMode != TrackAim.ModeNone) RequestTrackMode(TrackAim.ModeNone);
            _nvMaterial = null;
            DropFilter();
            DropPastLayers();
            DropCameras();
            _nearCam = _scaledCam = _galaxyCam = _farCam = null;
            _scaledRot = _galaxyRot = null;
            Mount = kept;
            _pan = kept.Pan;
            NoteKept(kept);
        }

        /* Whether a kept camera has nothing to draw for `shown`. It has then sent black saying why, unless it only waits for its layers. */
        private bool KeptShowsNothing(ShownFrame shown)
        {
            if (shown.Step == ShownStep.Hold) return true;
            switch (KeptFrames.Of(ref shown, PartEndUt))
            {
                case KeptPicture.Draw:
                    if (_nearCam != null || _layerTries > LayerTries) return false;
                    _layersWanted = true;
                    return true;
                case KeptPicture.Withheld:
                    PublishUndrawn(shown, UndrawnReason.Withheld);
                    return true;
                default:
                    PublishUndrawn(shown, UndrawnReason.PartAbsent);
                    return true;
            }
        }

        /* Whether BuildKeptLayers should be called now. KSP's own cameras, which the layers copy, come a moment after a scene starts. */
        internal bool LayersDue(float realNow)
        {
            if (!_layersWanted || realNow < _layersDueAt) return false;
            _layersDueAt = realNow + LayerRetrySeconds;
            if (_layerTries++ >= LayerTries) return true;
            foreach (var name in SourceCameras)
                if (FindKspCamerasByName(name).Count == 0) return false;
            return true;
        }

        /* Built as they were on the part, with its joints at rest; the next frame turns the head back to its aim. */
        internal void BuildKeptLayers()
        {
            _layersWanted = false;
            _layerTries = LayerTries + 1;
            (Mount as KeptMountSource)?.Rest();
            SetCameras();
            ApplyLayers();
            BuildHullcamFilter();
        }

        /* How far the local layers will reach once built: as far as the KSP cameras they copy. */
        private static double KeptLocalFar()
        {
            float realNow = Time.realtimeSinceStartup;
            if (realNow < s_farDueAt) return s_far;
            s_farDueAt = realNow + LayerRetrySeconds;
            double far = 0;
            foreach (var c in FindKspCamerasByName("Camera 00")) far = Math.Max(far, c.farClipPlane);
            foreach (var c in FindKspCamerasByName("Camera 01")) far = Math.Max(far, c.farClipPlane);
            return s_far = far;
        }

        /* Found again at most this often: DrawableAt may be asked of many instants a frame. */
        private static double s_far;
        private static float s_farDueAt;
    }
}
