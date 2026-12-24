using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Kerbcast
{
    /*
     * The part and kerbal cameras kept in an earlier scene, built again under their own
     * ids. Asked once a scene, and again once a save's cameras are taken in
     * after that: a game loaded straight into flight starts the scene before
     * its save is read. A camera kept during the scene is already there. A
     * live camera with the same id wins.
     */
    internal sealed class KeptCameraProvider : ICameraSourceProvider
    {
        private readonly KerbcastSettings _settings;
        private readonly string _ringDir;
        private readonly int _ringSlots;
        private readonly Func<KeptCameras> _kept;

        /* Made as a scene starts, which is when parts going away means something again. `kept` gives the scene's kept
           cameras with the length and hold as they are now: a save read after the scene started changes both. */
        public KeptCameraProvider(KerbcastSettings settings, string ringDir, int ringSlots, Func<KeptCameras> kept)
        {
            _settings = settings;
            _ringDir = ringDir;
            _ringSlots = ringSlots;
            _kept = kept;
            KeptCameraStore.SceneStarted();
        }

        /* A save's cameras were taken in after this scene brought its cameras back. */
        public bool Pending => _kept().RestoredSinceBringBack;

        public IEnumerable<ICamera> Enumerate(Vessel vessel, IReadOnlyCollection<uint> existingFlightIds)
        {
            var result = new List<ICamera>();
            var kept = _kept();
            if (!kept.BringBackDue) return result;

            /* The game's clock may not be set yet, and the time in its last save may be an old one: either only keeps a
               camera a moment longer. A game taken back in time drops its cameras from the store itself. */
            KeptCameraStore.GameLoaded(LightHistoryHost.CurrentGameIdentity());
            foreach (var record in kept.BringBack(Planetarium.GetUniversalTime(), existingFlightIds))
            {
                if (record.Kerbal != null)
                {
                    try
                    {
                        result.Add(new KerbalFaceCamera(record, _ringDir, _ringSlots, _settings.Width, _settings.Height));
                        kept.Adopt(record);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[Kerbcast] kept kerbal cam={record.FlightId} could not be brought back: {ex.Message}");
                        KeptCameraStore.Remove(record.FlightId);
                    }
                    continue;
                }
                KeptMountSource mount = null;
                try
                {
                    mount = new KeptMountSource(record.Mount, record.PartEndUt, record.PartDestroyed);
                    string part = mount.PartName;
                    var (renderW, renderH) = _settings.GetRenderSize(part);
                    var cam = new KerbcastCamera(mount, record.FlightId, _ringDir, _ringSlots, _settings.Width, _settings.Height,
                        renderW, renderH, _settings.GetInitialLayers(part), _settings.GetEnableAtmosphericFx(part), _settings.GetAtmosphericFxLayers(part));
                    cam.SetPanTarget(record.PanYaw, record.PanPitch);
                    cam.SetFov(record.Fov);
                    kept.Adopt(record);
                    result.Add(cam);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[Kerbcast] kept camera cam={record.FlightId} on part {record.Mount.PartName} could not be brought back: {ex.Message}");
                    mount?.Dispose();
                    KeptCameraStore.Remove(record.FlightId);
                }
            }
            if (result.Count > 0) Debug.Log($"[Kerbcast] {result.Count} camera(s) of parts that are gone brought back");
            return result;
        }
    }
}
