using System;
using System.Collections.Generic;
using System.Linq;
using HullcamVDS;
using Debug = UnityEngine.Debug;

namespace Kerbcast
{
    /* Today's discovery: every MuMechModuleHullCamera on the vessel's parts,
       one KerbcastCamera each, wire-id via CameraId.Synthetic. A part can
       carry multiple camera modules (booster fwd+aft), so iterate all. */
    internal sealed class HullcamProvider : ICameraSourceProvider
    {
        private readonly KerbcastSettings _settings;
        private readonly string _ringDir;
        private readonly int _ringSlots;

        public HullcamProvider(KerbcastSettings settings, string ringDir, int ringSlots)
        {
            _settings = settings;
            _ringDir = ringDir;
            _ringSlots = ringSlots;
        }

        /* Asked before a live part's camera is built under an id already in use, with the id and the part's craft: true when
           the camera there was kept from a part that had gone, and has now been disposed to make way. */
        internal Func<uint, Vessel, bool> ReplaceKept { get; set; }

        private bool Replaces(uint flightId, Part part)
        {
            if (ReplaceKept == null || part.State == global::PartStates.DEAD) return false;
            var craft = part.vessel;
            return craft != null && craft.state != Vessel.State.DEAD && ReplaceKept(flightId, craft);
        }

        public IEnumerable<ICamera> Enumerate(Vessel vessel, IReadOnlyCollection<uint> existingFlightIds)
        {
            var result = new List<ICamera>();
            foreach (var part in vessel.parts)
            {
                // Hullcam VDS patches an EVACamera onto every EVA kerbal part; the
                // crew provider already surfaces that kerbal's EVA POV as a labelled
                // KerbalFaceCamera, so skip the redundant part camera on an EVA
                // kerbal (EvaPovDedupe keeps the labelled one).
                bool ownerVesselIsEva = part.vessel != null && part.vessel.isEVA;
                int moduleIdx = 0;
                foreach (var hullcam in part.Modules.OfType<MuMechModuleHullCamera>())
                {
                    var mount = new HullcamMountSource(hullcam);
                    uint flightId = CameraId.Synthetic(part.flightID, moduleIdx, hullcam.cameraName);
                    if (!EvaPovDedupe.ShouldSurface(flightId, ownerVesselIsEva))
                    {
                        moduleIdx++;
                        continue;
                    }
                    if (existingFlightIds.Contains(flightId) && !Replaces(flightId, part))
                    {
                        moduleIdx++;
                        continue;
                    }

                    try
                    {
                        var partName = mount.PartName;
                        var initialLayers = _settings.GetInitialLayers(partName);
                        var enableFx = _settings.GetEnableAtmosphericFx(partName);
                        var fxLayers = _settings.GetAtmosphericFxLayers(partName);
                        var (renderW, renderH) = _settings.GetRenderSize(partName);
                        result.Add(new KerbcastCamera(
                            mount,
                            flightId,
                            _ringDir,
                            _ringSlots,
                            _settings.Width,
                            _settings.Height,
                            renderW,
                            renderH,
                            initialLayers,
                            enableFx,
                            fxLayers));
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[Kerbcast] skipping camera flightId={flightId} on part {part.partInfo?.name} (part.flightID={part.flightID}): {ex.Message}");
                    }
                    moduleIdx++;
                }
            }
            return result;
        }
    }
}
