using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Kerbcast
{
    /*
     * Part cameras that stay once their part is gone, for as long as the
     * lock's holder keeps history (KeptCameras decides which). With none
     * kept, every method here answers as if it were not there.
     */
    public sealed partial class KerbcastCore
    {
        private KeptCameras _kept;
        private KeptCameraProvider _keptProvider;
        /* Ended by KeptCameras while the camera list was being walked; disposed on the next frame. */
        private readonly List<uint> _keptEnded = new List<uint>();
        private float _kerbalsDueAt;
        /* The craft the player was flying when it was lost, while the game moves them to another; 0 otherwise. */
        private uint _lostCraft;
        private readonly PartLosses<Part> _losses = new PartLosses<Part>();

        /* With the length the holder keeps now, which can change at any call it makes. */
        private KeptCameras Kept
        {
            get
            {
                _kept.KeptSeconds = LightHistoryHost.KeptSeconds;
                _kept.Held = LightHistoryHost.KeptHeld;
                return _kept;
            }
        }

        private KeptCameraProvider StartKept()
        {
            _kept = new KeptCameras(
                id => Watched(id),
                id => CommandAuthority.ShownTimes.HasClock(id));
            return _keptProvider = new KeptCameraProvider(_settings, RingDir, RingSlots, () => Kept);
        }

        private bool Watched(uint flightId)
        {
            foreach (var cam in _cameras)
                if (cam.FlightId == flightId) return cam.Subscribed;
            return false;
        }

        /* Whether the Space Center has cameras to bring back when nothing else there needs Kerbcast. */
        private static bool KeptCamerasWait()
        {
            KeptCameraStore.GameLoaded(LightHistoryHost.CurrentGameIdentity());
            return (LightHistoryHost.KeptSeconds > 0 || LightHistoryHost.KeptHeld) && KeptCameraStore.Count > 0;
        }

        /*
         * Removes a created command camera for good. A network showing an
         * instant from before now plays on instead, unchangeable, until its
         * clock reaches now (EndDeletedNetworks); any other camera ends here.
         */
        internal bool DeleteCommandCamera(uint flightId)
        {
            double now = Planetarium.GetUniversalTime();
            if (_commandProvider == null || !PlaysOut(flightId, now) || !_commandProvider.PlayOut(flightId, now)) return DestroyCommandCamera(flightId);
            Debug.Log($"[Kerbcast][CMDCAM] network cam={flightId} deleted at UT={now:F2}; its feed plays on until the instant it shows gets there");
            return true;
        }

        private bool PlaysOut(uint flightId, double deletedUt)
        {
            double now = Planetarium.GetUniversalTime();
            bool shown = CommandAuthority.ShownTimes.TryShown(flightId, now, out double ut);
            return ShownCommandRules.PlaysOut(deletedUt, now, shown, ut, LightHistoryHost.KeptSeconds);
        }

        private Func<uint, double, bool> _playsOut;

        /* Ends every deleted network that has played out: each frame before anything is drawn, so none shows the present, and whenever a clock or the lock changes. */
        internal void EndDeletedNetworks()
        {
            if (_commandProvider == null) return;
            uint over;
            while ((over = _commandProvider.PlayedOut(_playsOut ?? (_playsOut = PlaysOut))) != 0)
            {
                Debug.Log($"[Kerbcast][CMDCAM] deleted network cam={over} has played out");
                if (!DestroyCommandCamera(over)) return;
            }
        }

        private void OnPartExplode(GameEvents.ExplosionReaction _) => _losses.Explosion();

        private void OnPartDied(Part part) => _losses.Died(part);

        /* The last moment a part's place on its craft can still be read. */
        private void OnPartWillDie(Part part)
        {
            if (part == null) return;
            bool destroyed = _losses.WillDie(part, part.partBuoyancy != null && part.partBuoyancy.dead);
            if (!Kept.InForce) return;
            for (int i = 0; i < _cameras.Count; i++)
            {
                if (!(_cameras[i] is KerbcastCamera cam) || cam.PartMount == null || !cam.OwnsPart(part)) continue;
                cam.PartMount.NoteCraft();
                _kept.PartWillDie(cam.FlightId, Planetarium.GetUniversalTime(), destroyed);
            }
        }

        /* Before the switch, while the craft being left still says whether it was lost. */
        private void OnVesselSwitching(Vessel from, Vessel to)
        {
            _lostCraft = from != null && from.state == Vessel.State.DEAD ? from.persistentId : 0;
        }

        /* Whether a camera's part is gone, which without history kept is just that its objects are. */
        private bool PartGone(ICamera cam) =>
            Kept.InForce && cam is KerbcastCamera kc && kc.PartMount != null ? _kept.IsGone(kc.FlightId, kc.PartMount.Life) : !cam.IsAlive;

        /* Whether a camera stays when the player changes to `vessel`. One whose part is gone, or left standing on the wreck of the craft they lost, is kept from here on, and so is a kerbal camera whose kerbal is no longer in the scene. */
        private bool StaysOnSwitch(ICamera cam, Vessel vessel)
        {
            if (cam is KerbalFaceCamera kfc)
            {
                if (kfc.IsKept) return _kept.IsKept(kfc.FlightId);
                return Kept.InForce && !kfc.FoundLive && KeepPastPart(kfc, partSurvived: false);
            }
            if (!(cam is KerbcastCamera kc)) return false;
            if (kc.IsKept) return _kept.IsKept(kc.FlightId);
            var part = kc.PartMount;
            if (part == null || !Kept.InForce) return false;
            var life = part.Life;
            bool wreck = _lostCraft != 0 && LightHistoryHost.CameOff(part.CraftPid, _lostCraft);
            return _kept.KeepOnSwitch(kc.FlightId, life, vessel != null && kc.Vessel == vessel, wreck)
                && KeepPastPart(kc, partSurvived: !_kept.IsGone(kc.FlightId, life));
        }

        /* Keeps a camera whose part has gone, or whose kerbal has, in place in the list and with its viewers. False when it is to be disposed as it always was. */
        private bool KeepPastPart(ICamera cam, bool partSurvived)
        {
            if (cam is KerbalFaceCamera kfc) return KeepPastKerbal(kfc);
            if (!(cam is KerbcastCamera kc) || kc.PartMount == null || !Kept.InForce) return false;
            uint id = kc.FlightId;
            double now = Planetarium.GetUniversalTime();
            var record = kc.PartMount.KeepAs(id, _kept.EndUt(id, now), partSurvived, _kept.WasDestroyed(id, now), kc.PanYaw, kc.PanPitch, kc.Fov);
            if (!_kept.TryKeep(record, out uint? evicted))
            {
                _kept.Drop(id);
                return false;
            }
            if (evicted.HasValue) _keptEnded.Add(evicted.Value);
            try
            {
                kc.SwapMount(new KeptMountSource(record.Mount, record.PartEndUt, record.PartDestroyed));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Kerbcast] cam={id} cannot be kept without its part: {ex}");
                _kept.Drop(id);
                return false;
            }
            Debug.Log($"[Kerbcast] cam={id} kept {(partSurvived ? "past the loss of its craft" : "past the end of its part")} at UT {record.PartEndUt:F1}");
            return true;
        }

        /* A kerbal camera whose kerbal left the scene, went out of reach or died goes on, black or with a still portrait for the instants it is given. */
        private bool KeepPastKerbal(KerbalFaceCamera kfc)
        {
            if (kfc.IsKept) return _kept.IsKept(kfc.FlightId);
            if (!Kept.InForce) return false;
            uint id = kfc.FlightId;
            var record = kfc.KeepAs(kfc.LostAt(Planetarium.GetUniversalTime()));
            if (!_kept.TryKeep(record, out uint? evicted))
            {
                _kept.Drop(id);
                return false;
            }
            if (evicted.HasValue) _keptEnded.Add(evicted.Value);
            kfc.Keep(record.PartEndUt);
            Debug.Log($"[Kerbcast] kerbal cam={id} kept past its kerbal leaving the scene at UT {record.PartEndUt:F1}");
            return true;
        }

        /* A live part takes its camera's id back. The kept camera goes first, since the two share a ring file, and before the store lets go of it, so its aims stay ended with its part. */
        private bool ReplaceKept(uint flightId, Vessel craft)
        {
            if (!_kept.GivesWayTo(flightId, craft == FlightGlobals.ActiveVessel)) return false;
            DisposeKept(flightId);
            _kept.Drop(flightId);
            return true;
        }

        private void DisposeKept(uint flightId)
        {
            for (int i = _cameras.Count - 1; i >= 0; i--)
            {
                var cam = _cameras[i];
                bool kept = cam is KerbcastCamera kc ? kc.IsKept : cam is KerbalFaceCamera kfc && kfc.IsKept;
                if (cam.FlightId != flightId || !kept) continue;
                _cameras.RemoveAt(i);
                Debug.Log($"[Kerbcast] kept cam={flightId} ends");
                cam.Dispose();
            }
        }

        /* Each frame: lets go of the kept cameras whose time is up, and builds the layers of at most one that has something to draw. */
        private void TendKept()
        {
            _losses.Settle();
            if (_keptProvider != null && _keptProvider.Pending) BringBackKept();
            if (_kept.Count == 0 && _keptEnded.Count == 0) return;
            FindKeptKerbals();
            Kept.Expire(Planetarium.GetUniversalTime(), _keptEnded);
            for (int i = 0; i < _keptEnded.Count; i++)
                if (!_kept.IsKept(_keptEnded[i])) DisposeKept(_keptEnded[i]);
            _keptEnded.Clear();

            for (int i = 0; i < _cameras.Count; i++)
            {
                if (!(_cameras[i] is KerbcastCamera kc) || !kc.IsKept || !kc.LayersDue(Time.realtimeSinceStartup)) continue;
                /* Layers copy KSP's own cameras, which must not be throttled then (see RebuildCameraList). */
                bool wasThrottled = _mainScreenThrottled;
                if (wasThrottled) RestoreMainScreen();
                try { kc.BuildKeptLayers(); }
                catch (Exception ex) { Debug.LogWarning($"[Kerbcast] cam={kc.FlightId} could not build its layers again: {ex}"); }
                if (wasThrottled && ReadThrottleDesired()) ApplyMainScreenThrottle();
                break;
            }
        }

        /* Four times a second: a kept kerbal camera whose kerbal is in the scene again shows it live again, and is no longer kept. */
        private void FindKeptKerbals()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _kerbalsDueAt) return;
            _kerbalsDueAt = now + 0.25f;
            for (int i = 0; i < _cameras.Count; i++)
            {
                if (!(_cameras[i] is KerbalFaceCamera kfc) || !kfc.IsKept || !kfc.FoundLive) continue;
                kfc.Unkeep();
                _kept.Drop(kfc.FlightId);
                Debug.Log($"[Kerbcast] kerbal cam={kfc.FlightId} found its kerbal in the scene again");
            }
        }

        /* The cameras of a save read after this scene first brought its kept cameras back. */
        private void BringBackKept()
        {
            var existing = new HashSet<uint>();
            foreach (var cam in _cameras) existing.Add(cam.FlightId);
            foreach (var cam in _keptProvider.Enumerate(null, existing))
            {
                if (_qualityController != null && _qualityController.Level > 0) cam.ApplyAutoShed(_qualityController.Level);
                _cameras.Add(cam);
            }
        }

        /*
         * The scene is about to unload: what was lost in this very frame, and
         * what stands on the wreck of the craft the player lost, is kept as on
         * a switch. Where each kept camera points is taken for the next scene,
         * and the store closes, since from here on parts go only because the
         * scene does.
         */
        private void CloseKept()
        {
            try
            {
                if (!Kept.InForce) return;
                OnVesselSwitching(FlightGlobals.ActiveVessel, null);
                for (int i = _cameras.Count - 1; i >= 0; i--)
                    if (StaysOnSwitch(_cameras[i], null) && _cameras[i] is KerbcastCamera kc)
                        KeptCameraStore.Refresh(kc.FlightId, kc.PanYaw, kc.PanPitch, kc.Fov);
            }
            /* The rest of the teardown must still run. */
            catch (Exception ex) { Debug.LogError($"[Kerbcast] keeping cameras for the next scene threw: {ex}"); }
            finally { KeptCameraStore.SceneEnding(); }
        }
    }
}
