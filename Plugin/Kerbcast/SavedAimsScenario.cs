using System.Collections.Generic;
using UnityEngine;

namespace Kerbcast
{
    /* Carries each part camera's pan and zoom in the save file. */
    [KSPScenario(ScenarioCreationOptions.AddToAllGames, GameScenes.SPACECENTER, GameScenes.FLIGHT, GameScenes.TRACKSTATION)]
    internal sealed class SavedAimsScenario : ScenarioModule
    {
        internal static readonly SavedAims Aims = new SavedAims();

        public override void OnSave(ConfigNode node)
        {
            try
            {
                foreach (var line in Aims.Write(PartsInGame())) node.AddValue(SavedAims.Key, line);
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[Kerbcast] camera aims not saved: {ex.Message}");
            }
        }

        public override void OnLoad(ConfigNode node)
        {
            try
            {
                int unread = Aims.Read(node.GetValues(SavedAims.Key));
                if (unread > 0) Debug.LogWarning($"[Kerbcast] {unread} saved camera aim(s) could not be read; those cameras start centred");
            }
            catch (System.Exception ex)
            {
                Aims.Clear();
                Debug.LogWarning($"[Kerbcast] camera aims not loaded: {ex.Message}");
            }
        }

        /* The flight id of every part of every craft in the game, loaded or not. */
        private static HashSet<uint> PartsInGame()
        {
            var parts = new HashSet<uint>();
            if (FlightGlobals.Vessels != null)
                foreach (var v in FlightGlobals.Vessels)
                {
                    if (v == null) continue;
                    if (v.loaded)
                    {
                        foreach (var p in v.parts) if (p != null) parts.Add(p.flightID);
                    }
                    else if (v.protoVessel?.protoPartSnapshots != null)
                        foreach (var pp in v.protoVessel.protoPartSnapshots) if (pp != null) parts.Add(pp.flightID);
                }
            var proto = HighLogic.CurrentGame?.flightState?.protoVessels;
            if (proto != null)
                foreach (var pv in proto)
                    if (pv?.protoPartSnapshots != null)
                        foreach (var pp in pv.protoPartSnapshots) if (pp != null) parts.Add(pp.flightID);
            return parts;
        }
    }
}
