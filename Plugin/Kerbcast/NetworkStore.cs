using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Kerbcast
{
    /*
     * The current save's camera networks, kept in
     * saves/<game>/Kerbcast/networks.cfg rather than in the save itself, so a
     * revert or a quickload never takes them back. A craft merge is the
     * exception: it is game state, so its new ids reach the file only once
     * the game has saved the merge. Applies viewers' saves and
     * deletes, runs each network's camera in this scene under its fixed
     * flightId, and publishes every network, mods' included, to the sidecar in
     * global.networks.json. A save or delete is all or nothing: if its camera
     * refuses or the file cannot be written, it is undone and answered with
     * the reason.
     */
    internal sealed class NetworkStore
    {
        private const string Tag = "[Kerbcast][NETWORK]";
        private const string HostIdPrefix = "host-";
        private const float JsonCheckSeconds = 1f;
        /* Rules are read again on the game's craft events; this sweep only catches an event some mod kept from firing. */
        private const float RuleSweepSeconds = 30f;
        private const int TokensKept = 256;

        private static readonly SavedNetworkTokens Tokens = new SavedNetworkTokens(TokensKept);

        private readonly string _jsonPath;
        private readonly string _cfgPath;
        private SavedNetworkSet _set = new SavedNetworkSet();
        /* The file is there but could not be read: saving now would replace it, so saves are refused. */
        private bool _unreadable;
        /* A game save settled a merge but the file could not take it: the next game save tries again. */
        private bool _settledUnwritten;
        private readonly SavedNetworkPublisher _publisher;
        private float _jsonCooldown;
        private readonly List<CommandCameraProvider.HostNetwork> _hosts = new List<CommandCameraProvider.HostNetwork>();
        private readonly SavedWatchWaits _watchWaits = new SavedWatchWaits();
        private readonly NetworkRuleCraft _ruleCraft = new NetworkRuleCraft();
        private readonly List<RuleCraft> _craft = new List<RuleCraft>();
        private bool _ruleReadFailed;
        /* A craft came, went or changed: rules are read again on the next Tick, once however many events arrived. */
        private bool _ruleDirty = true;
        private float _ruleSweepIn = RuleSweepSeconds;
        private bool _sceneCraftSeen;
        private bool _camerasStarted;

        public NetworkStore(string ringDir)
        {
            _jsonPath = Path.Combine(ringDir, SavedNetworkSet.JsonFileName);
            string folder = HighLogic.SaveFolder;
            _cfgPath = string.IsNullOrEmpty(folder) ? null
                : Path.Combine(KSPUtil.ApplicationRootPath, "saves", folder, "Kerbcast", SavedNetworkSet.FileName);
            _publisher = new SavedNetworkPublisher(Write);
            GameEvents.onVesselPersistentIdChanged.Add(OnMerged);
            GameEvents.onGameStateSaved.Add(OnGameSaved);
            SubscribeCraftEvents(true);
        }

        /*
         * The events that can change which craft a rule matches: a craft
         * made, docked, undocked or split, destroyed, recovered or removed
         * from the Tracking Station, renamed or retyped (KSP's rename dialog
         * sets both and fires one event), or rebuilt with other parts.
         */
        private void SubscribeCraftEvents(bool on)
        {
            if (on)
            {
                GameEvents.onVesselCreate.Add(OnCraftChanged);
                GameEvents.onVesselDestroy.Add(OnCraftChanged);
                GameEvents.onVesselWasModified.Add(OnCraftChanged);
                GameEvents.onVesselPartCountChanged.Add(OnCraftChanged);
                GameEvents.onVesselRename.Add(OnCraftRenamed);
                GameEvents.onVesselRecovered.Add(OnCraftRecovered);
                GameEvents.onVesselTerminated.Add(OnCraftTerminated);
                GameEvents.onVesselsUndocking.Add(OnCraftUndocking);
                GameEvents.onPartCouple.Add(OnPartCouple);
                GameEvents.onFlightReady.Add(OnFlightReady);
            }
            else
            {
                GameEvents.onVesselCreate.Remove(OnCraftChanged);
                GameEvents.onVesselDestroy.Remove(OnCraftChanged);
                GameEvents.onVesselWasModified.Remove(OnCraftChanged);
                GameEvents.onVesselPartCountChanged.Remove(OnCraftChanged);
                GameEvents.onVesselRename.Remove(OnCraftRenamed);
                GameEvents.onVesselRecovered.Remove(OnCraftRecovered);
                GameEvents.onVesselTerminated.Remove(OnCraftTerminated);
                GameEvents.onVesselsUndocking.Remove(OnCraftUndocking);
                GameEvents.onPartCouple.Remove(OnPartCouple);
                GameEvents.onFlightReady.Remove(OnFlightReady);
            }
        }

        private void OnCraftChanged(Vessel _) => _ruleDirty = true;
        private void OnCraftRenamed(GameEvents.HostedFromToAction<Vessel, string> _) => _ruleDirty = true;
        private void OnCraftRecovered(ProtoVessel _, bool __) => _ruleDirty = true;
        private void OnCraftTerminated(ProtoVessel _) => _ruleDirty = true;
        private void OnCraftUndocking(Vessel _, Vessel __) => _ruleDirty = true;
        private void OnPartCouple(GameEvents.FromToAction<Part, Part> _) => _ruleDirty = true;
        private void OnFlightReady() => _ruleDirty = true;

        /* Leaving the scene: no request may change anything now. One that arrives is carried into the next scene. */
        public bool Stopped => _publisher.Stopped;

        public void Load()
        {
            if (_cfgPath == null) return;
            var log = new List<string>();
            try
            {
                _unreadable = SavedNetworkFile.Load(_cfgPath, log, out _set) == SavedNetworkFile.LoadResult.Unreadable;
            }
            catch (Exception ex)
            {
                _unreadable = true;
                log.Add($"{_cfgPath} could not be read ({ex.Message}); saved networks are read only until it can");
            }
            _set.InUse = id => KerbcastCore.Instance?.CommandProvider?.IsPlayingOut(id) ?? false;
            foreach (var line in log) Debug.LogWarning($"{Tag} {line}");
            if (!_unreadable && _set.Networks.Count > 0) Debug.Log($"{Tag} {_set.Networks.Count} saved network(s) loaded from {_cfgPath}");
        }

        /* Every saved network's camera for this scene, before the first camera list is built. One that fails is logged and skipped. */
        public void StartCameras()
        {
            RefreshRuleMembers();
            foreach (var n in _set.Networks) Start(n);
            _camerasStarted = true;
        }

        /* Each rule's matches among the game's craft now, read only when some network has a rule. `only` limits it to one network. */
        private void RefreshRuleMembers(SavedNetwork only = null)
        {
            if (only == null)
            {
                _ruleDirty = false;
                _ruleSweepIn = RuleSweepSeconds;
            }
            bool gathered = false;
            foreach (var n in _set.Networks)
            {
                if ((only != null && n != only) || (n.Rule == null && n.RuleMembers.Count == 0)) continue;
                if (n.Rule != null && !gathered)
                {
                    try { _ruleCraft.Gather(_craft); }
                    catch (Exception ex)
                    {
                        /* Members stay as they were rather than all leaving at once. */
                        if (!_ruleReadFailed) Debug.LogWarning($"{Tag} could not read the game's craft for network rules: {ex}");
                        _ruleReadFailed = true;
                        return;
                    }
                    _ruleReadFailed = false;
                    gathered = true;
                }
                if (!n.SetRuleMembers(_craft)) continue;
                Debug.Log($"{Tag} '{n.Name}' ({n.NetworkId}) rule matches {n.RuleMembers.Count} craft"
                    + (n.RuleMembersOmitted > 0 ? $", {n.RuleMembersOmitted} more past the {NetworkMath.MaxVantages} vantage limit" : ""));
                if (only != null || !_camerasStarted) continue;
                /* A save starts or edits its camera next; any other running camera takes its new members in place, and one that is not running starts now that it may have somewhere to stand. */
                _jsonCooldown = 0f;
                if (!KerbcastControl.UpdateSavedNetwork(n, false) && KerbcastCore.Instance?.CommandProvider?.IsNetwork(n.FlightId) == false) Start(n);
            }
        }

        /* `carried` restores a lock holder's aim instead of the saved watch, and the new camera opens on the field the old one showed. */
        private bool Start(SavedNetwork n, LiveAim carried = null)
        {
            try
            {
                uint id = KerbcastControl.StartSavedNetwork(n, out string error, out bool waitsForCraft, carried);
                if (id != 0)
                {
                    if (waitsForCraft) _watchWaits.Add(n);
                    return true;
                }
                Debug.LogWarning($"{Tag} '{n.Name}' ({n.NetworkId}) not started: {error}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} '{n.Name}' ({n.NetworkId}) not started: {ex}");
            }
            return false;
        }

        /* A saved network's camera, which only a delete removes. */
        public bool IsSaved(uint flightId) => _set.FindByFlightId(flightId) != null;

        /* False when the token was applied earlier this game session, so a carried-over repeat changes nothing. */
        public static bool Claim(string token) => Tokens.Claim(token);

        public void Apply(CommandCameraRequest r, KerbcastCore core)
        {
            var outcome = r.Op == CommandRequestOp.DeleteNetwork ? Delete(r, core) : Save(r, core);
            if (!outcome.Ok) Debug.LogWarning($"{Tag} request {r.Id} refused: {outcome.Code}: {outcome.Text}");
            Tokens.Remember(outcome);
            _set.Record(outcome, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Publish(core, force: true);
        }

        /* A token already applied changes nothing, but the client retrying it hears its answer again. */
        public void Replay(CommandCameraRequest r, KerbcastCore core)
        {
            if (!Tokens.TryLast(r.Token, out var last))
            {
                Debug.Log($"{Tag} request {r.Id}: token {r.Token} already claimed, with no answer to repeat");
                return;
            }
            Debug.Log($"{Tag} request {r.Id}: token {r.Token} already applied; answering again");
            _set.Record(last, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Publish(core, force: true);
        }

        private SavedNetworkOutcome Refusal(CommandCameraRequest r)
        {
            if (r.NetworkId.StartsWith(HostIdPrefix, StringComparison.Ordinal))
                return SavedNetworkOutcome.Refused(r.Token, r.NetworkId, SavedNetworkCodes.NotOwner, "a mod made this network; only it can change it");
            if (_unreadable || _cfgPath == null)
                return SavedNetworkOutcome.Refused(r.Token, r.NetworkId, SavedNetworkCodes.WriteFailed, "the save's networks file can not be read");
            return default;
        }

        private SavedNetworkOutcome Save(CommandCameraRequest r, KerbcastCore core)
        {
            var refused = Refusal(r);
            if (refused.Code != null) return refused;
            /* What only the game can check (a surface vantage's body), before anything is stored. */
            if (r.RefusalCode == null && r.Vantages.Count > 0 && SavedNetworkSet.Check(r) == null)
            {
                var specs = new List<NetworkVantageSpec>(r.Vantages.Count);
                foreach (var v in r.Vantages) specs.Add(new NetworkVantageSpec { Vantage = v.Vantage, Label = v.Label, Fallback = v.Fallback });
                var probe = new SavedNetwork { MinHoldUt = r.MinHoldUt, MinHoldRealSeconds = r.MinHoldRealSeconds, MarginStops = r.MarginStops };
                string why = CommandCameraProvider.NetworkInvalid(specs, probe.Tuning);
                if (why != null) return SavedNetworkOutcome.Refused(r.Token, r.NetworkId, SavedNetworkCodes.BadVantage, why);
            }
            var outcome = _set.Save(r, NewId, out var before, out var saved);
            if (!outcome.Ok || saved == null) return outcome;
            RefreshRuleMembers(saved);
            /* Read before the edit touches the camera, so a revert can restore it too. */
            LiveAim live = before != null && core.CommandAuthority.Registered ? KerbcastControl.LiveAimOf(saved.FlightId) : null;
            if (!Run(core, before, saved, live))
            {
                Revert(core, before, saved, live);
                return SavedNetworkOutcome.Refused(r.Token, r.NetworkId, SavedNetworkCodes.NotRunning,
                    "the game could not start the network's camera; nothing changed");
            }
            if (!Persist())
            {
                Revert(core, before, saved, live);
                return SavedNetworkOutcome.Refused(r.Token, r.NetworkId, SavedNetworkCodes.WriteFailed,
                    "the networks file could not be written; nothing changed");
            }
            Debug.Log(before == null
                ? $"{Tag} '{saved.Name}' ({saved.NetworkId}) created by a viewer, cam={saved.FlightId}"
                : $"{Tag} '{saved.Name}' ({saved.NetworkId}) edited by a viewer, revision {saved.Revision}");
            return outcome;
        }

        private SavedNetworkOutcome Delete(CommandCameraRequest r, KerbcastCore core)
        {
            var refused = Refusal(r);
            if (refused.Code != null) return refused;
            var target = _set.Find(r.NetworkId);
            int at = target != null ? _set.IndexOf(target) : -1;
            var outcome = _set.Delete(r, out var removed);
            if (removed == null) return outcome;
            if (!Persist())
            {
                _set.Undo(null, null, removed, at);
                return SavedNetworkOutcome.Refused(r.Token, r.NetworkId, SavedNetworkCodes.WriteFailed,
                    "the networks file could not be written; nothing changed");
            }
            core.DeleteCommandCamera(removed.FlightId);
            Debug.Log($"{Tag} '{removed.Name}' ({removed.NetworkId}) deleted by a viewer");
            return outcome;
        }

        /* A saved network's camera after a save: started, changed in place, or rebuilt under the same flightId when it was not running. */
        private bool Run(KerbcastCore core, SavedNetwork before, SavedNetwork saved, LiveAim live)
        {
            if (before == null)
            {
                /* A new network may take the slot, and so the id, of one deleted before. */
                CommandOrders.Forget(saved.FlightId);
                return Start(saved);
            }
            var plan = SavedNetwork.PlanEdit(before, saved, core.CommandProvider.IsNetwork(saved.FlightId), core.CommandAuthority.Registered);
            if (plan.Rebuild)
            {
                core.DestroyCommandCamera(saved.FlightId);
                return Start(saved, plan.CarryLiveAim ? live : null);
            }
            return KerbcastControl.UpdateSavedNetwork(saved, plan.ApplyWatch);
        }

        /* Puts a save back as it was, camera included. */
        private void Revert(KerbcastCore core, SavedNetwork before, SavedNetwork saved, LiveAim live)
        {
            _set.Undo(before, saved);
            core.DestroyCommandCamera(saved.FlightId);
            if (before != null) Start(saved, live);
        }

        /* The lock changed and every aim was dropped: a saved network goes back to the craft it is saved to watch. */
        public void ReapplyWatches()
        {
            if (Stopped) return;
            foreach (var n in _set.Watching()) KerbcastControl.ApplySavedWatch(n);
        }

        /* The live camera already rides the survivor; this keeps the definitions from naming a craft that no longer exists. */
        private void OnMerged(uint oldPid, uint newPid)
        {
            _ruleDirty = true;
            if (Stopped || IsClash(oldPid, newPid) || !_set.FollowMerge(oldPid, newPid)) return;
            Debug.Log($"{Tag} craft {oldPid} merged into {newPid}; saved networks follow, and the file once the game saves");
            _jsonCooldown = 0f;
        }

        /* A renumbered newcomer is not a dock: the saved ids still name the right craft. The lookup can throw while a craft registers, inside a GameEvent. */
        private static bool IsClash(uint oldPid, uint newPid)
        {
            try { return VesselIdentity.IsClash(oldPid, newPid); }
            catch (Exception) { return true; }
        }

        private void OnGameSaved(Game game)
        {
            if (Stopped || _unreadable || _cfgPath == null) return;
            try
            {
                var craft = game?.flightState?.protoVessels;
                if (craft == null) return;
                var ids = new HashSet<uint>();
                foreach (var pv in craft)
                    if (pv != null) ids.Add(pv.persistentId);
                if (!_set.SettleMerges(ids.Contains) && !_settledUnwritten) return;
                _settledUnwritten = !Persist();
                if (!_settledUnwritten) Debug.Log($"{Tag} the game saved; merged craft ids written to {_cfgPath}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} could not settle craft merges on a game save: {ex}");
            }
        }

        /*
         * A viewer pointed a camera: a saved network's watch follows a craft
         * aim or a return to the default (the active vessel). A path aim is
         * live only, and the lock owner's aims never come through here.
         */
        public void ViewerAimed(uint flightId, CommandAimSpec aim, string token, KerbcastCore core)
        {
            if (Stopped || !CameraId.IsNetworkId(flightId) || _unreadable) return;
            if (aim != null && aim.Kind != "vessel") return;
            if (!_set.SetWatch(flightId, aim?.PersistentId ?? 0, out var before, out var saved)) return;
            if (Persist()) Debug.Log($"{Tag} cam={flightId} retargeted by a viewer; its saved watch follows");
            else
            {
                _set.Undo(before, saved);
                _set.Record(SavedNetworkOutcome.Refused(token, saved.NetworkId, SavedNetworkCodes.WriteFailed,
                    "the networks file could not be written; the saved watch is unchanged"), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            Publish(core, force: true);
        }

        /* Every frame: rules are read again after a craft event or every RuleSweepSeconds, and the file is checked once a second, or at once after a change, and rewritten only when it differs. */
        public void Tick(KerbcastCore core)
        {
            if (Stopped) return;
            bool craftLoaded = KerbcastControl.SceneCraftLoaded;
            if (_watchWaits.Any && craftLoaded)
                foreach (var n in _watchWaits.Take(_set.Find)) KerbcastControl.SettleSavedWatch(n);
            if (craftLoaded && !_sceneCraftSeen)
            {
                _sceneCraftSeen = true;
                _ruleDirty = true;
            }
            _ruleSweepIn -= Time.unscaledDeltaTime;
            if (craftLoaded && (_ruleDirty || _ruleSweepIn <= 0f)) RefreshRuleMembers();
            _jsonCooldown -= Time.unscaledDeltaTime;
            if (_jsonCooldown > 0f) return;
            Publish(core, force: false);
        }

        /* Leaving the scene: nothing runs and nothing can be saved until the next one starts. */
        public void Stop()
        {
            if (Stopped) return;
            GameEvents.onVesselPersistentIdChanged.Remove(OnMerged);
            GameEvents.onGameStateSaved.Remove(OnGameSaved);
            SubscribeCraftEvents(false);
            _publisher.Stop(_set.Json(_ => false, null, editable: false));
        }

        private void Publish(KerbcastCore core, bool force)
        {
            if (Stopped) return;
            _jsonCooldown = JsonCheckSeconds;
            var provider = core.CommandProvider;
            var hosts = new List<SavedNetwork>();
            if (provider != null)
            {
                provider.HostNetworks(_hosts);
                foreach (var h in _hosts) hosts.Add(HostDefinition(h));
            }
            string json = _set.Json(id => provider != null && provider.IsNetwork(id), hosts, editable: !_unreadable && _cfgPath != null);
            _publisher.Publish(json, force);
        }

        private static SavedNetwork HostDefinition(CommandCameraProvider.HostNetwork h)
        {
            var n = new SavedNetwork
            {
                NetworkId = HostIdPrefix + h.FlightId,
                Name = string.IsNullOrEmpty(h.Name) ? NetworkMath.DefaultName : h.Name,
                Owner = h.Owner.Length > 0 ? h.Owner : "a mod",
                HostFlightId = h.FlightId,
                MinHoldUt = h.Tuning.MinHoldUt,
                MinHoldRealSeconds = h.Tuning.MinHoldRealSeconds,
                MarginStops = h.Tuning.MarginStops,
            };
            if (KerbcastControl.Find(h.FlightId)?.Rig is CommandCameraRig gr && gr.Aim != null && gr.Aim.Kind == CommandAimKind.Vessel)
                n.WatchPersistentId = gr.Aim.PersistentId;
            if (h.Vantages != null)
                foreach (var v in h.Vantages)
                    n.Vantages.Add(new SavedVantage { Vantage = v.Vantage, Label = v.Label, Fallback = v.Fallback });
            return n;
        }

        private bool Write(string json)
        {
            try
            {
                var tmp = _jsonPath + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(_jsonPath)) File.Delete(_jsonPath);
                File.Move(tmp, _jsonPath);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} {_jsonPath} write failed: {ex.Message}");
                return false;
            }
        }

        private bool Persist()
        {
            try
            {
                SavedNetworkFile.Save(_cfgPath, _set.ToCfg());
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} {_cfgPath} write failed: {ex.Message}");
                return false;
            }
        }

        private static string NewId() => "n" + Guid.NewGuid().ToString("N").Substring(0, 12);
    }
}
