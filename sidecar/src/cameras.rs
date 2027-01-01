//! Per-camera state owned by the sidecar.
//!
//! The plugin (writer side) creates one ring file per Hullcam VDS part,
//! keyed by KSP's stable `Part.flightID`. The sidecar (reader side) globs
//! `<shm_dir>/*.ring`, parses the filename's stem as a u32 flight ID, and
//! maintains a registry of `CameraState` keyed by that ID.
//!
//! Each `CameraState` owns one mmap ring, one lazy-initialised
//! `EncoderBackend` (created on first frame so it sees the actual ring
//! dimensions), and a list of `VideoTrack` weak refs, one per
//! peer-track subscribed to this camera. The consume loop iterates the
//! registry once per tick, encodes only cameras with `subscribers > 0`,
//! and fans the resulting NALs out to every alive track.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Weak};
use std::time::{Duration, Instant};

use crate::webrtc::video_track::{CaptureTime, VideoTrack};
use serde::{Deserialize, Serialize};
use tokio::sync::{Mutex, RwLock};
use tracing::{info, warn};

use crate::anchors::{boot_nonce, peer_owner, validate_anchor_set, AnchorTable};
use crate::commands::{
    validate_aim, validate_create, validate_delete_network, validate_save_network, CommandOp,
    CommandQueue, COMMANDS_FILE, COMMANDS_SIGNAL_FILE,
};
use crate::encoder::{
    align_down, aligned_cover, EncoderBackend, SessionHealth, MIN_ENCODE_DIMENSION,
};
use crate::feed_watch::{FeedVerdict, FeedWatch};
use crate::ladder::Tier;
use crate::protocol::{
    CameraKind, CameraLifecycle, CameraState as ProtocolCameraState, CaptureState, CommandAim,
    CommandAimKind, CommandCentreInfo, CommandNetworkInfo, CommandTarget, CommandTrackState,
    CreateCommandCameraPayload, CrewLocation, DeleteNetworkPayload, DestroyCommandCameraPayload,
    DisplaySizeReport, ErrorCode, Layer, LensLevelsPayload, NetworkDefinitionsPayload,
    NetworkResultPayload, QualityPreset, ResumePayload, SaveNetworkPayload, SetCommandAimPayload,
    SettingsStatePayload, SiteCatalogPayload, SiteKind, TrackMode,
};
use crate::rate::RateWindow;
use crate::send_tally::SendTally;
use crate::shared_mem::{ChangeSignal, ControlBlock, MmapFrameRing};

/// Filesystem identity for a `.ring` file: distinguishes "same path, same
/// underlying file" from "same path, file was unlinked and a new one
/// created in its place". The inode on unix.
#[cfg(unix)]
fn ring_file_identity(path: &Path) -> std::io::Result<u64> {
    use std::os::unix::fs::MetadataExt;
    Ok(std::fs::metadata(path)?.ino())
}

/** The file index on Windows, read the way std's own `metadata` reads it (std
keeps `file_index` unstable). A delete and recreate gets a new index even
within one clock tick, where the last write time can come out the same and
hide the swap. The handle asks for no access rights, so the plugin's open
mapping cannot refuse it. */
#[cfg(windows)]
fn ring_file_identity(path: &Path) -> std::io::Result<u64> {
    use std::os::windows::fs::OpenOptionsExt;
    use std::os::windows::io::AsRawHandle;
    use windows::Win32::Foundation::HANDLE;
    use windows::Win32::Storage::FileSystem::{
        GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION,
    };

    let file = std::fs::OpenOptions::new().access_mode(0).open(path)?;
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: `file` keeps the handle open across the call and `info` is a valid out pointer
    unsafe { GetFileInformationByHandle(HANDLE(file.as_raw_handle()), &mut info) }?;
    Ok((u64::from(info.nFileIndexHigh) << 32) | u64::from(info.nFileIndexLow))
}

/// File the host writes ~1Hz with "1" (in a flight scene) or "0" (not).
/// Separate from `global.status.json` because the session-persistent host
/// outlives the flight-only status writer and must report the non-flight
/// state too.
pub const INFLIGHT_FILE: &str = "global.inflight";

/// Parse the `global.inflight` body. `Some(true)`/`Some(false)` for the
/// "1"/"0" the host writes; `None` for anything else (missing, partial).
pub fn parse_in_flight(body: &str) -> Option<bool> {
    match body.trim() {
        "1" => Some(true),
        "0" => Some(false),
        _ => None,
    }
}

/// The ground stations the plugin lists, rewritten only when they change.
/// Kept out of `global.status.json`, which is written every second.
pub const SITES_FILE: &str = "global.sites.json";

/// The plugin's camera networks and the outcome of the latest network
/// requests, rewritten on every change.
pub const NETWORKS_FILE: &str = "global.networks.json";

/// How many request outcomes the sidecar remembers having sent, well above
/// the few the plugin keeps in the file.
const SEEN_RESULTS_KEPT: usize = 256;

/// An outcome the plugin wrote this long ago is still sent to the peers
/// connected when the sidecar first reads the file: a sidecar that restarted
/// while a request was in flight must not lose its answer.
const RECENT_RESULT_MS: u64 = 30_000;

/// Milliseconds since the Unix epoch, as the plugin stamps its outcomes.
pub fn unix_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

/* A retried request reuses its token and earns a new outcome, so the token alone does not name one. */
fn outcome_key(token: &str, at_ms: Option<u64>) -> String {
    format!("{token}@{}", at_ms.unwrap_or(0))
}

/// On-disk shape of `global.networks.json`.
#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
struct NetworksFile {
    #[serde(default)]
    networks: Vec<crate::protocol::NetworkDefinition>,
    #[serde(default)]
    editable: Option<bool>,
    #[serde(default)]
    results: Vec<FileResult>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FileResult {
    #[serde(flatten)]
    result: NetworkResultPayload,
    #[serde(default)]
    at_ms: Option<u64>,
}

/// What one read of `global.networks.json` brought that clients have not seen.
#[derive(Debug, Default, PartialEq)]
pub struct NetworksNews {
    /// The definitions, when they differ from the last read (the first included).
    pub definitions: Option<NetworkDefinitionsPayload>,
    /// Request outcomes not sent before.
    pub results: Vec<NetworkResultPayload>,
}

#[derive(Debug, Default)]
struct NetworksSeen {
    definitions: Option<NetworkDefinitionsPayload>,
    /// Outcomes already sent, by `outcome_key`. None until the first read,
    /// which sends only outcomes from the last `RECENT_RESULT_MS`: older
    /// ones predate this process's clients.
    results: Option<std::collections::VecDeque<String>>,
}

/// On-disk shape of `global.status.json` — the plugin → sidecar push
/// half of the IPC. The plugin rewrites this file at ~1Hz with the
/// current effective state for every tracked camera plus the global
/// KSP framerate and adaptive shed level.
///
/// `Serialize` is derived too so `GET /dumpLogs` can replay buffered
/// snapshots straight back to the harness as JSONL. `PartialEq` powers
/// the dedup that keeps the buffer small (the consume loop polls at
/// ~62Hz; the plugin writes at ~1Hz).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct GlobalStatusFile {
    ksp_fps: f32,
    shed_level: u32,
    #[serde(default)]
    cameras: Vec<PerCameraStatus>,
    /// Effective state of the KSP main render throttle. Written by the
    /// plugin from `_throttleEffective` each status cycle. Absent in
    /// older plugin writes; defaults to `false` so existing data is safe.
    #[serde(default)]
    throttle_main_screen: bool,
    /// Background-background ceiling currently in force, in fps, after the plugin's
    /// background shed rung. The plugin owns this number; the sidecar only knows
    /// which cameras nobody is displaying. Absent in older plugin writes and
    /// 0 when the operator left background capture off, both of which mean "no background capture",
    /// so every camera keeps being asked for the primary rate as before.
    #[serde(default)]
    background_capture_fps: f32,
    /// The plugin's primary capture rate (settings.cfg MaxCaptureFps). Absent in
    /// older plugin writes, which pace at `DEFAULT_PRIMARY_CAPTURE_FPS`.
    #[serde(default)]
    max_capture_fps: Option<f32>,
    /// Mission-time capture clock (see `SettingsStatePayload`). All three
    /// absent in older plugin writes; `None` => no clock, surfaced as
    /// "unknown" to consumers.
    #[serde(default)]
    capture_ut: Option<f64>,
    #[serde(default)]
    capture_epoch: Option<u32>,
    #[serde(default)]
    time_warp_rate: Option<f64>,
    /// Unix wall-clock milliseconds when the plugin sampled `capture_ut`.
    /// Plugin and sidecar share a machine, so the sidecar can age the clock
    /// up to the moment it sends. Absent in older plugin writes.
    #[serde(default)]
    capture_wall_ms: Option<f64>,
    /// Command camera lenses in this save. Absent when no game is loaded
    /// and in older plugin writes.
    #[serde(default)]
    lens_levels: Option<LensLevelsPayload>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PerCameraStatus {
    flight_id: u32,
    render_width: u32,
    render_height: u32,
    operator_width: u32,
    operator_height: u32,
    #[serde(default)]
    layers: Vec<Layer>,
    #[serde(default)]
    operator_layers: Vec<Layer>,
    #[serde(default)]
    fov: f32,
    /// A command camera's zoom limits now: its narrowest field follows the
    /// Tracking Station level and the optics setting, which change after
    /// the manifest is written. Absent for other cameras.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    fov_min: Option<f32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    fov_max: Option<f32>,
    #[serde(default)]
    pan_yaw: f32,
    #[serde(default)]
    pan_pitch: f32,
    /// The plugin's CURRENT applied auto-track mode (0=none/1=active-vessel/
    /// 2=target), echoed up so the read path can reflect a kOS-set value. Read
    /// only when `track_report_seq` advances (a kOS SetTrackMode). Int, not the
    /// enum, because the plugin hand-writes this JSON.
    #[serde(default)]
    track_mode: u32,
    /// Monotonic counter the plugin bumps ONLY on a kOS-facade SetTrackMode
    /// (never when applying a control-block flush — the anti-loop guard). The
    /// sidecar adopts the reported `track_mode` when this advances, exactly
    /// once per kOS set.
    #[serde(default)]
    track_report_seq: u32,
    /// Aim and visibility of a command camera. Absent for every other
    /// kind. A malformed object is dropped rather than failing the whole
    /// status read, so one bad camera cannot freeze every feed's state.
    #[serde(
        default,
        deserialize_with = "lenient_command_track",
        skip_serializing_if = "Option::is_none"
    )]
    command_track: Option<CommandTrackState>,
    /// A command camera's target, range, Tracking Station level, target list
    /// and current vantage craft. Absent for every other kind; a malformed
    /// object is dropped. The key stays `commandCentre` so plugins and
    /// sidecars of either version read each other's files.
    #[serde(
        default,
        rename = "commandCentre",
        deserialize_with = "lenient_command_targets",
        skip_serializing_if = "Option::is_none"
    )]
    command_targets: Option<CommandTargetsStatus>,
    /// When a kept part camera's part ended and whether it was seen
    /// destroyed. Absent while the part exists and in older plugin writes.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    part_end_ut: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    part_destroyed: Option<bool>,
}

/// The per-write part of a command camera's `CommandCentreInfo`. The plugin
/// rounds every range to 3 significant figures, so an unchanged list compares
/// equal from one write to the next and only a visible move re-broadcasts.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct CommandTargetsStatus {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    aim_kind: Option<CommandAimKind>,
    #[serde(default)]
    subject_persistent_id: u32,
    #[serde(default)]
    chosen_persistent_id: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    range_m: Option<f64>,
    #[serde(default)]
    tracking_level: u32,
    /// UT of the write; not compared when deciding whether the list changed.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    ut: Option<f64>,
    #[serde(default)]
    targets: Vec<CommandTarget>,
    #[serde(default)]
    vantage_persistent_id: u32,
    /// Where a camera network camera stands now; the manifest only has
    /// the site it was built at. Absent on every other camera, and dropped
    /// alone when malformed.
    #[serde(
        default,
        deserialize_with = "lenient_part",
        skip_serializing_if = "Option::is_none"
    )]
    site: Option<CommandSiteStatus>,
    /// A camera network camera's vantages; dropped alone when malformed.
    #[serde(
        default,
        deserialize_with = "lenient_part",
        skip_serializing_if = "Option::is_none"
    )]
    network: Option<CommandNetworkInfo>,
}

/// The site a camera network camera stands at now, as the plugin writes it
/// beside the camera's targets.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct CommandSiteStatus {
    site_key: String,
    #[serde(default)]
    site_kind: SiteKind,
    display_name: String,
    #[serde(default)]
    body: String,
    #[serde(default)]
    latitude: f64,
    #[serde(default)]
    longitude: f64,
    #[serde(default)]
    altitude: f64,
}

/// One optional part of a command camera's status, `None` when it is
/// malformed, so a bad part never costs the rest of the status.
fn lenient_part<'de, D, T>(d: D) -> Result<Option<T>, D::Error>
where
    D: serde::Deserializer<'de>,
    T: serde::de::DeserializeOwned,
{
    let value = serde_json::Value::deserialize(d)?;
    if value.is_null() {
        return Ok(None);
    }
    match serde_json::from_value(value) {
        Ok(v) => Ok(Some(v)),
        Err(e) => {
            tracing::debug!(error = %e, "command status part parse failed; dropping it");
            Ok(None)
        }
    }
}

/// Whether a command camera's subject, range or targets moved. A later `ut`
/// on the same content is not a change: a client keeps the UT the content
/// first had. An earlier one is (a load or revert ran time back), so
/// clients see the content again from the UT the game is at now.
fn command_targets_changed(
    a: &Option<CommandTargetsStatus>,
    b: &Option<CommandTargetsStatus>,
) -> bool {
    if let (Some(x), Some(y)) = (a, b) {
        if let (Some(before), Some(now)) = (x.ut, y.ut) {
            if now < before {
                return true;
            }
        }
    }
    let strip = |s: &Option<CommandTargetsStatus>| {
        s.clone().map(|mut s| {
            s.ut = None;
            s
        })
    };
    strip(a) != strip(b)
}

fn lenient_command_targets<'de, D>(d: D) -> Result<Option<CommandTargetsStatus>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let value = serde_json::Value::deserialize(d)?;
    if value.is_null() {
        return Ok(None);
    }
    match serde_json::from_value(value) {
        Ok(c) => Ok(Some(c)),
        Err(e) => {
            tracing::debug!(error = %e, "command targets parse failed; dropping it");
            Ok(None)
        }
    }
}

/*
 * Whether a command track moved enough to tell viewers. Its `ut` advances on
 * every status write, and a still craft's range and bracket wobble below
 * anything visible; broadcasting those alone would send every viewer a camera
 * update each second for nothing.
 */
fn command_track_changed(a: &Option<CommandTrackState>, b: &Option<CommandTrackState>) -> bool {
    fn near(a: Option<f64>, b: Option<f64>, tol: f64) -> bool {
        match (a, b) {
            (Some(x), Some(y)) => (x - y).abs() <= tol,
            (None, None) => true,
            _ => false,
        }
    }
    match (a, b) {
        (None, None) => false,
        (Some(a), Some(b)) => {
            let range_tol = a.range_m.unwrap_or(0.0).abs() * 1e-3;
            a.has_fix != b.has_fix
                || !near(a.range_m, b.range_m, range_tol)
                || a.occluded != b.occluded
                || a.occluder != b.occluder
                || a.sunlit != b.sunlit
                || !near(a.bracket_half_px, b.bracket_half_px, 0.5)
                || a.frame_height_px != b.frame_height_px
                || a.framing_fits != b.framing_fits
                || !near(a.true_offset_px, b.true_offset_px, 0.5)
                || a.authority != b.authority
                || a.blank != b.blank
                || a.events != b.events
        }
        _ => true,
    }
}

fn lenient_command_track<'de, D>(d: D) -> Result<Option<CommandTrackState>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let value = serde_json::Value::deserialize(d)?;
    if value.is_null() {
        return Ok(None);
    }
    match serde_json::from_value(value) {
        Ok(track) => Ok(Some(track)),
        Err(e) => {
            // debug, not warn: the status file is re-read every consume tick.
            tracing::debug!(error = %e, "command track parse failed; dropping it");
            Ok(None)
        }
    }
}

/// Project the wire `SettingsStatePayload` out of an on-disk status snapshot.
fn settings_from_status(s: &GlobalStatusFile) -> SettingsStatePayload {
    let now_ms = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs_f64() * 1000.0)
        .unwrap_or(0.0);
    settings_from_status_at(s, now_ms)
}

/// Longest the sidecar ages the capture clock past its write. A status write
/// lands about once a second, so anything older means a paused or stalled game.
const MAX_CAPTURE_CLOCK_AGE_MS: f64 = 1500.0;

/*
 * The capture clock aged from the plugin's write to `now_ms`, so a consumer
 * extrapolating from arrival is not a poll interval behind the video.
 */
fn settings_from_status_at(s: &GlobalStatusFile, now_ms: f64) -> SettingsStatePayload {
    let capture_ut = match (s.capture_ut, s.capture_wall_ms) {
        (Some(ut), Some(wall)) => {
            let age_ms = (now_ms - wall).clamp(0.0, MAX_CAPTURE_CLOCK_AGE_MS);
            Some(ut + age_ms / 1000.0 * s.time_warp_rate.unwrap_or(1.0))
        }
        (ut, _) => ut,
    };
    SettingsStatePayload {
        throttle_main_screen: s.throttle_main_screen,
        capture_ut,
        capture_epoch: s.capture_epoch,
        time_warp_rate: s.time_warp_rate,
        lens_levels: s.lens_levels.clone(),
    }
}

/// Diff result from a status poll. Empty vec / None when nothing
/// changed so the consume loop can skip broadcasting.
#[derive(Debug, Default)]
pub struct StatusDelta {
    pub adaptive_shed: Option<(u32, f32)>, // (level, ksp_fps)
    pub changed_cameras: Vec<ProtocolCameraState>,
    /// Set when any global setting (throttle, or the mission-time capture
    /// clock) changed since the last poll. The consume loop broadcasts one
    /// `SettingsState` carrying the full current payload when this is `Some`.
    pub settings: Option<SettingsStatePayload>,
    /// The plugin's background-background ceiling moved (operator change, or background capture
    /// rung shedding / restoring under load). Every capturing in the background camera's requested
    /// rate derives from it, so the consume loop reflushes control blocks.
    pub background_ceiling_changed: bool,
}

/// Membership churn from one `rescan` pass over the shm dir. With the
/// sidecar persisting for the whole KSP session, a scene change shows up
/// as `removed` (flight exit deletes every ring) followed, one or more
/// ticks later, by `attached` (the next flight recreates them, often
/// with the same flight ids). The consume loop uses `attached` to rebind
/// surviving peer subscriptions and pushes a fresh camera snapshot on
/// any churn.
#[derive(Debug, Default)]
pub struct RescanOutcome {
    /// Destroyed-tombstone transitions not yet broadcast to peers.
    pub newly_destroyed: Vec<u32>,
    /// Flight ids whose rings were attached this pass.
    pub attached: Vec<u32>,
    /// Flight ids dropped this pass: normal teardowns plus destroyed
    /// tombstones pruned because the camera set changed.
    pub removed: Vec<u32>,
}

/// In-memory mirror of a camera's control state. The data-channel message
/// handlers mutate this struct and the registry's `flush_control` publishes the
/// full state to the camera's shared-memory control block
/// (`<flight_id>.control.bin`, read by the plugin), so independent setters
/// (SetLayers, SetRenderSize, SetFov, …) compose cleanly without clobbering each
/// other. (`Serialize` is retained only for `/dumpLogs`-style debug output.)
#[derive(Debug, Clone, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ControlState {
    /// Whether at least one peer is subscribed to this camera. Drives
    /// the plugin's subscriber-aware capture skip: when `false` the
    /// plugin disables the per-camera layer renders and short-circuits
    /// Refresh(), so unsubscribed cameras cost nothing on the KSP
    /// side. Always emitted (no `skip_serializing_if`) so the field
    /// is unambiguously present in the JSON — the plugin treats
    /// "field missing" as `false` for safety.
    pub subscribed: bool,
    /// Operator-requested layer mask. Empty = "fall back to settings.cfg
    /// initial mask on the plugin side"; populated = explicit override.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub layers: Vec<Layer>,
    /// Operator-requested render size. None = "use settings.cfg initial".
    #[serde(skip_serializing_if = "Option::is_none")]
    pub width: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub height: Option<u32>,
    /// Operator-requested camera FoV in degrees. None = "leave Hullcam's
    /// default alone". Ignored for parts where `supports_zoom == false`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fov: Option<f32>,
    /// Operator-requested pan/tilt in degrees. None = "neutral / rest".
    /// Ignored for parts where `supports_pan == false` (the fixed-mount
    /// majority); honored by steerable mounts (`DC.TurretCam`, `hc.launchcam`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pan_yaw: Option<f32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pan_pitch: Option<f32>,
    /// Persistent pan velocity, normalised -1..=1 per axis. `None` =
    /// unchanged (the plugin keeps the last rate); `Some(0.0)` = stop.
    /// The plugin integrates these into `pan_yaw`/`pan_pitch` every frame.
    /// Sign matches the absolute pan: +yaw = right, +pitch = up.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pan_yaw_rate: Option<f32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pan_pitch_rate: Option<f32>,
    /// Persistent zoom velocity, normalised -1..=1. +1 = zoom in (FoV
    /// decreasing). `None` = unchanged; `Some(0.0)` = stop. The plugin
    /// integrates this into the FoV target every frame.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub zoom_rate: Option<f32>,
    /// Monotonic counter bumped on every *absolute* pan command
    /// (`apply_pan_change`). control.json is a full-state snapshot
    /// re-serialised on every command, so the stale `pan_yaw`/`pan_pitch`
    /// ride along on unrelated writes (and on the rate-stop flush itself).
    /// While a rate integrates the plugin's target away from that stale
    /// absolute, re-applying it would snap the camera back. The plugin
    /// therefore applies the absolute pan only when `pan_seq` *changes*,
    /// so a re-serialised stale value is idempotent but a genuine new
    /// absolute (even one re-issuing the same value) still lands. Rate
    /// commands and the disconnect deadman do NOT bump it.
    pub pan_seq: u32,
    /// As `pan_seq`, for absolute FoV (`apply_fov_change`).
    pub fov_seq: u32,
    /// Viewer-requested quality clamp: an index into the plugin's
    /// `QualityClamp.ViewerScales` table (0 = full, 3 = quarter), mapped
    /// from the protocol's `QualityPreset` by `viewer_level()`. `None` =
    /// auto, no viewer clamp. Last write wins across peers. The plugin
    /// combines it as max(adaptive shed level scale-wise, viewer level):
    /// it can only lower quality below the operator ceiling, never
    /// raise it, and never touches the adaptive machinery.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub viewer_level: Option<u32>,
    /// Server-authoritative auto-track mode for a pan+zoom camera (the
    /// operator's persistent intent). `None` = not tracking. Flushed to the
    /// control block for the plugin, and published in the protocol
    /// `CameraState.track_mode` so every browser reflects it. A browser track
    /// overrides a kOS aim on the same camera; `None` hands aiming back to kOS.
    #[serde(skip_serializing_if = "track_mode_is_none")]
    pub track_mode: TrackMode,
    /// Monotonic counter bumped on every authoritative `track_mode` change (a
    /// browser `SetTrackTarget` OR the sidecar adopting a kOS report). Flushed
    /// to the control block; the plugin applies `track_mode` only when this
    /// changes (edge-trigger), so the every-flush stale value can't revert a
    /// kOS-set mode. Same pattern as `pan_seq`/`fov_seq`.
    #[serde(default)]
    pub track_seq: u32,
    /// Requested capture rate in fps. `None` = capture at the primary rate,
    /// which is the behaviour predating background capture and stays the default. A low value is a
    /// background background capture: the camera is subscribed but nothing is displaying it at
    /// size, so it is paced far below primary to keep a recent frame available
    /// without paying full capture cost.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub capture_fps: Option<f32>,
    /// Keep the render size where it is (a viewer is recording). Not stored
    /// here by any setter: `flush_control` derives it from the camera's
    /// holds on every write, so no flush path can drop it.
    #[serde(default)]
    pub size_held: bool,
}

/// serde skip helper: keep the debug JSON clean for the common not-tracking case.
fn track_mode_is_none(m: &TrackMode) -> bool {
    *m == TrackMode::None
}

/// Status-echo int (0=none/1=active-vessel/2=target) -> TrackMode. Anything
/// unrecognised is treated as not-tracking. Mirrors the plugin's mapping.
fn track_mode_from_u32(v: u32) -> TrackMode {
    match v {
        1 => TrackMode::ActiveVessel,
        2 => TrackMode::Target,
        _ => TrackMode::None,
    }
}

/// Public shape returned by `GET /cameras` — what a browser sees before
/// it picks a subscription set. Operator-readable fields (`part_title`,
/// `camera_name`, `vessel_name`) come from the plugin's `<id>.info.json`
/// manifest; falling back to defaults if the manifest's missing or
/// unreadable. Capability fields tell clients which controls to render
/// per camera (zoom slider / pan stick).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CameraInfo {
    pub flight_id: u32,
    /// Part-destruction lifecycle. Reflects the camera's last-known
    /// state from `info.json`. Destroyed cameras remain in the list so
    /// the UI can show a "SIGNAL LOST" badge until the next vessel change
    /// clears the registry. `"active"` for live cameras.
    pub lifecycle: CameraLifecycle,
    /// Whether this is a Hullcam part camera or a per-kerbal face camera.
    pub kind: CameraKind,
    /// The kerbal's `ProtoCrewMember.persistentID`. `None` for part cameras.
    pub kerbal_persistent_id: Option<u32>,
    /// Which source a kerbal camera is currently rendering. `None` for
    /// part cameras.
    pub crew_location: Option<CrewLocation>,
    /// Station identity for a command camera; omitted for
    /// every other kind.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub command_centre: Option<CommandCentreInfo>,
    /// Server-authoritative auto-track mode for a pan+zoom camera. `None` =
    /// not tracking. Every browser reflects this.
    pub track_mode: TrackMode,
    pub max_width: u32,
    pub max_height: u32,
    /// The game's own id of the part a part camera sits on, not `flight_id`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub part_flight_id: Option<u32>,
    /// See the protocol `CameraState` for the meaning of these.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub part_end_ut: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub part_destroyed: Option<bool>,
    pub part_name: String,
    pub part_title: String,
    pub camera_name: String,
    pub vessel_name: String,
    pub supports_zoom: bool,
    pub fov: f32,
    pub fov_min: f32,
    pub fov_max: f32,
    pub supports_pan: bool,
    pub pan_yaw_min: f32,
    pub pan_yaw_max: f32,
    pub pan_pitch_min: f32,
    pub pan_pitch_max: f32,
    pub encoder_bitrate_bps: u32,
    pub target_bitrate_bps: u32,
    pub degrade_level: f32,
    /// See the protocol `CameraState` for the meaning of these.
    pub target_capture_fps: f32,
    pub displayed: bool,
    pub capture_fps: f32,
    pub sent_fps: f32,
    pub keyframes_sent: u64,
    pub keyframe_requests_received: u64,
    pub display_size: Option<DisplaySizeReport>,
}

/// Primary capture rate a plugin predating the `maxCaptureFps` status field
/// paces at (its settings.cfg default).
pub const DEFAULT_PRIMARY_CAPTURE_FPS: f32 = 30.0;

/// Per-camera rate and stream counters, computed when `/cameras` is served or a
/// camera state is built for peers.
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct CameraStats {
    pub target_capture_fps: f32,
    pub displayed: bool,
    pub capture_fps: f32,
    pub sent_fps: f32,
    pub keyframes_sent: u64,
    pub keyframe_requests_received: u64,
    pub display_size: Option<DisplaySizeReport>,
}

/// Manifest the plugin writes alongside the ring file. Static for the
/// camera's lifetime — vessel renames mid-flight aren't reflected
/// until the next vessel change. Capability fields are read from the
/// Hullcam module on the plugin side: `supportsZoom = true` iff the
/// part is `MuMechModuleHullCameraZoom`; `supportsPan = true` only once
/// the planned mod extension adds steerable mounts.
///
/// When the plugin destroys a Hullcam part it rewrites this file with
/// `lifecycle: "destroyed"` and removes the `.ring` file. The sidecar
/// must detect the transition and clean up.
#[derive(Debug, Clone, Deserialize)]
struct InfoManifest {
    #[allow(dead_code)] // echo-only — we already know the flight_id from the filename
    flight_id: u32,
    /// Absent / unknown values treated as `Active` per the protocol spec.
    #[serde(default)]
    lifecycle: CameraLifecycle,
    #[serde(default)]
    part_flight_id: Option<u32>,
    #[serde(default)]
    part_name: String,
    #[serde(default)]
    part_title: String,
    #[serde(default)]
    camera_name: String,
    #[serde(default)]
    vessel_name: String,
    #[serde(default)]
    supports_zoom: bool,
    #[serde(default)]
    fov: f32,
    #[serde(default)]
    fov_min: f32,
    #[serde(default)]
    fov_max: f32,
    #[serde(default)]
    supports_pan: bool,
    #[serde(default)]
    pan_yaw_min: f32,
    #[serde(default)]
    pan_yaw_max: f32,
    #[serde(default)]
    pan_pitch_min: f32,
    #[serde(default)]
    pan_pitch_max: f32,
    /// `"part"` or `"kerbal"`. Empty/absent (existing part cameras predate
    /// this field) is treated as `"part"`: see `CameraKind`.
    #[serde(default)]
    kind: String,
    /// The kerbal's `ProtoCrewMember.persistentID`. `None` for part cameras.
    #[serde(default)]
    kerbal_persistent_id: Option<u32>,
    /// `"seat"` or `"eva"`. `None` for part cameras.
    #[serde(default)]
    crew_location: Option<String>,
    /// The command camera's site key and kind, present only on `"command"`
    /// manifests.
    #[serde(default)]
    site_key: Option<String>,
    #[serde(default)]
    site_kind: Option<String>,
    #[serde(default)]
    vantage_persistent_id: Option<u32>,
    /// Set on a command camera created at runtime.
    #[serde(default)]
    command_created: Option<bool>,
    /// The creating client's token, on a camera a client created.
    #[serde(default)]
    command_token: Option<String>,
    #[serde(default)]
    station_node_name: Option<String>,
    #[serde(default)]
    station_name: Option<String>,
    #[serde(default)]
    station_body: Option<String>,
    #[serde(default)]
    station_latitude: Option<f64>,
    #[serde(default)]
    station_longitude: Option<f64>,
    #[serde(default)]
    station_altitude: Option<f64>,
}

pub struct CameraState {
    pub flight_id: u32,
    pub ring: MmapFrameRing,
    /// Filesystem identity (inode on unix, file index on windows) of the
    /// `.ring` file this entry attached to. `RebuildCameraList` on the
    /// plugin side can delete and recreate a ring at the same path within
    /// one Unity frame for a camera whose part persists across a vessel
    /// switch, without writing a `destroyed` tombstone (that's reserved for
    /// actual part destruction). A same-second delete+recreate can share an
    /// mtime, so identity — not mtime — is what `rescan` compares to notice
    /// the file underneath changed and reattach instead of leaving the mmap
    /// pointed at the unlinked original.
    pub ring_identity: u64,
    /// Which attach of this flight id this entry is, from 1. See the protocol
    /// `CameraState::attach`.
    pub attach: u32,
    pub max_width: u32,
    pub max_height: u32,
    /// Whether this is a Hullcam part camera or a per-kerbal face camera.
    pub kind: CameraKind,
    /// The kerbal's `ProtoCrewMember.persistentID`. `None` for part cameras.
    pub kerbal_persistent_id: Option<u32>,
    /// Which source a kerbal camera is currently rendering. `None` for
    /// part cameras. Interior-mutable: a kerbal's feed reuses one ring
    /// across the seat<->EVA switch, so `rescan` updates this in place on
    /// the live `Arc<CameraState>` when the plugin rewrites the manifest
    /// (a fresh attach is never triggered by the switch). Read via
    /// `crew_location()`.
    crew_location: std::sync::Mutex<Option<CrewLocation>>,
    /// The site key on the last frame read from a command camera's ring, to
    /// notice a camera network's cut.
    frame_site: std::sync::Mutex<Option<String>>,
    /// Where the frames read from the ring stand between runs of pictures.
    frame_run: std::sync::Mutex<FrameRun>,
    /// Station identity for a command camera. Static for the
    /// camera's life (the station does not move).
    pub command_centre: Option<CommandCentreInfo>,
    /// The game's own id of the part a part camera sits on, not `flight_id`.
    pub part_flight_id: Option<u32>,
    pub part_name: String,
    pub part_title: String,
    /* (camera_name, vessel_name), locked because a camera network rename changes both on the live camera. */
    names: std::sync::Mutex<(String, String)>,
    pub supports_zoom: bool,
    pub fov_default: f32,
    pub fov_min: f32,
    pub fov_max: f32,
    pub supports_pan: bool,
    pub pan_yaw_min: f32,
    pub pan_yaw_max: f32,
    pub pan_pitch_min: f32,
    pub pan_pitch_max: f32,
    /// Current lifecycle state. Set once to `Destroyed` on first detection
    /// of `lifecycle: "destroyed"` in info.json; never flips back to `Active`.
    /// Stored as an `AtomicBool` (true = destroyed) for lock-free reads in
    /// the encode path.
    pub destroyed: AtomicBool,
    /// Tracks whether we've already sent the destruction notification to
    /// peers. Prevents duplicate broadcasts when the consume loop re-reads
    /// the tombstone on a subsequent tick before info.json is deleted.
    pub destruction_broadcast_sent: AtomicBool,
    /// Sidecar-side mirror of the plugin's control file. Mutated by
    /// data-channel messages (SetLayers / SetRenderSize); the registry's
    /// `write_control` flushes the full struct to disk on each change so
    /// fields stay in sync — setting layers doesn't clobber an
    /// already-set render size.
    pub control: Mutex<ControlState>,
    /// Persistent shared-memory control block this camera's state is written
    /// to (`<flight_id>.control.bin`, replacing the old `.control.json`).
    /// Lazily created on first flush and kept for the camera's life so the
    /// seqlock counter keeps advancing across writes (recreating it would
    /// reset the counter and the plugin's change detection would miss a write).
    /// A `std::sync::Mutex`, not the tokio one — the mmap write is synchronous
    /// and never held across an await.
    pub control_block: std::sync::Mutex<Option<ControlBlock>>,
    /// Whether this camera's ring is moving while it has viewers.
    pub feed_watch: std::sync::Mutex<FeedWatch>,
    /// The camera's own encoder at the ring's size, and the viewer tracks it
    /// feeds.
    pub full: TierEncoder,
    /// A lighter stream (half size, half rate) for viewers whose link cannot
    /// carry Full. Encodes only while some viewer is on it.
    pub reduced: TierEncoder,
    /// Most-recent target bitrate, computed as the min across active
    /// subscribers' REMB estimates (so the slowest receiver doesn't
    /// drop the whole stream). 0 = no REMB received yet; consume loop
    /// falls back to the CLI default.
    pub target_bitrate_bps: AtomicU32,
    /// Per-SSRC REMB estimates from active subscribers. Updated by
    /// the peer's RTCP drain loop; consume loop reads + takes the min
    /// to produce `target_bitrate_bps`.
    pub bandwidth_estimates: Mutex<std::collections::HashMap<u32, u32>>,
    /// SetDegrade level (0.0..=1.0), last-writer-wins. Degrade is a
    /// property of the camera's game state (a vessel's comms strength),
    /// not of any one viewer, and the single shared encoder can only
    /// emit one degrade anyway — so this is a single per-camera scalar,
    /// not a per-peer reduction. Whichever subscriber wrote last owns it;
    /// a well-behaved driver re-asserts every tick.
    /// Stored as bits-of-f32 in an AtomicU32 to keep the hot path
    /// lock-free (encode_and_fan_out runs per-frame, the f32 is
    /// already bit-pattern-stable for our levels).
    pub effective_degrade: AtomicU32,
    /// Auto-track mode published to browsers (0=none/1=active-vessel/2=target),
    /// the cheap lock-free mirror of `ControlState.track_mode`. `ControlState`
    /// is the flush-to-plugin snapshot; this atomic is the publish source read
    /// by `list()`/`protocol_state` without locking. `apply_track_target` is the
    /// single writer and sets both, so they can't drift.
    pub track_mode_bits: AtomicU32,
    /// Last kOS-report seq the sidecar has consumed for this camera (from the
    /// plugin's status echo). `poll_status` adopts the reported track_mode when
    /// the incoming seq differs from this, then stores it — so a level-triggered
    /// echo is adopted exactly once per kOS set (no re-adopt loop). Starts 0.
    pub last_track_report_seq: AtomicU32,
    /// When the last frame sent to the tracks was captured. The consume loop
    /// skips a frame captured too soon after it, so a writer capturing faster
    /// than the configured `fps` cannot drive the encoder past it.
    pub last_sent: Mutex<Option<CaptureTime>>,
    pub last_sequence: AtomicU64,
    /// Count of peer-tracks currently subscribed. Encoder runs only when > 0.
    pub subscribers: AtomicUsize,
    /// Promoted out of background capture but not yet renderable — set when display demand
    /// appears, cleared when a keyframe is emitted.
    pub ramping: AtomicBool,
    /// Holds back a falling render size; see `ShrinkDelay`.
    pub shrink_delay: std::sync::Mutex<ShrinkDelay>,
    /// Per-consumer reported display size in px, keyed by `peer_id` (stable for
    /// the connection's lifetime, present at the report site AND every teardown
    /// site). Auto-resolution takes the per-dimension MAX across live entries;
    /// entries are FORGOTTEN on unsubscribe / disconnect / peer-reap so the max
    /// relaxes when a large-display consumer leaves (the v1.6.3 clear-on-
    /// departure lesson). Mirrors `bandwidth_estimates` (a per-consumer map that
    /// reduces), NOT the `effective_degrade` scalar — display size is a genuine
    /// per-consumer need, not a camera-global property.
    pub display_sizes: Mutex<std::collections::HashMap<u32, (u32, u32, Instant)>>,
    /// Operator `SetRenderSize` CAP (even, clamped to the ring max), or `None`
    /// = uncapped. The effective render size is min(auto MAX-across-consumers,
    /// this cap): a manual size can only LOWER what auto would pick, never raise
    /// it past what consumers actually need.
    pub manual_render_cap: Mutex<Option<(u32, u32)>>,
    /// Peers currently forcing this camera to the ring ceiling (e.g. a
    /// full-resolution recording), keyed by `peer_id`. OR-aggregated: forced
    /// while ANY entry is present, released once the set is empty. Mirrors
    /// `display_sizes` (per-peer, forgotten on unsubscribe / disconnect / peer
    /// reap), not `effective_degrade` (a camera-global scalar): forcing is a
    /// genuine per-consumer demand, not a camera-wide property.
    pub forced_full_res: Mutex<std::collections::HashSet<u32>>,
    /// Peers recording this camera, keyed by `peer_id`: while any is present
    /// the plugin keeps the render size where it is (see `SetSizeHold`).
    /// Forgotten alongside `forced_full_res`.
    pub size_holds: Mutex<std::collections::HashSet<u32>>,
    /// Frames the plugin produced into the ring, counted from sequence advances.
    pub capture_rate: RateWindow,
    /// Encoded frames handed to at least one track.
    pub sent_rate: RateWindow,
    /// Why frames were or were not sent, for the `--telemetry` report.
    pub send_tally: SendTally,
    pub keyframes_sent: AtomicU64,
    pub keyframe_requests_received: AtomicU64,
}

impl CameraState {
    /// Whether a viewer may set this camera's field of view or zoom rate. A
    /// command camera frames its subject itself, so it never takes a manual
    /// zoom, whatever its manifest says.
    pub fn takes_manual_zoom(&self) -> bool {
        self.supports_zoom && self.kind != CameraKind::Command
    }

    /// Add a track to this camera and bump the subscriber count. Returns
    /// the count after the increment so the caller can request a keyframe
    /// on the 0→1 transition. Adding a track the camera already feeds is a
    /// no-op: a Subscribe can race the rescan's own resync and bind it twice.
    pub async fn add_track(&self, track: Arc<VideoTrack>) -> usize {
        let (mut full, reduced) = self.lock_tracks().await;
        let fed = |list: &Vec<Weak<VideoTrack>>| {
            list.iter()
                .any(|w| w.upgrade().is_some_and(|t| Arc::ptr_eq(&t, &track)))
        };
        if fed(&full) || fed(&reduced) {
            return self.subscribers.load(Ordering::Acquire);
        }
        full.push(Arc::downgrade(&track));
        self.subscribers.fetch_add(1, Ordering::AcqRel) + 1
    }

    /// Drop the subscriber count by `n` (used when a peer goes away with
    /// multiple subscribed tracks). Stale weak refs get pruned by the
    /// consume loop on the next tick.
    pub fn release(&self, n: usize) {
        self.subscribers.fetch_sub(n, Ordering::AcqRel);
    }

    /// Remove a *specific, still-alive* track — the explicit `Unsubscribe`
    /// path of the dynamic slot model. Unlike the consume loop's pruner
    /// (which collects Weaks that have gone dead because a peer dropped),
    /// here the track Arc is still owned by the peer as a reusable slot, so
    /// it won't appear dead; we match it by pointer, drop its Weak, and
    /// decrement the subscriber count ourselves. The fan-out pruner therefore
    /// never double-counts it (it's already out of the list). Returns the
    /// subscriber count after the decrement; removing a track this camera
    /// isn't feeding is a no-op.
    pub async fn remove_track(&self, track: &Arc<VideoTrack>) -> usize {
        let mut removed = 0;
        {
            let (mut full, mut reduced) = self.lock_tracks().await;
            for tracks in [&mut *full, &mut *reduced] {
                let before = tracks.len();
                tracks.retain(|w| !w.upgrade().is_some_and(|t| Arc::ptr_eq(&t, track)));
                removed += before - tracks.len();
            }
        }
        for tier in self.tiers() {
            tier.forget_pending(track).await;
        }
        if removed > 0 {
            self.subscribers.fetch_sub(removed, Ordering::AcqRel);
        }
        self.subscribers.load(Ordering::Acquire)
    }

    /// How hard this camera is currently being captured, as published to
    /// consumers. With background capture off (the default) this is the binary
    /// it has always been: subscribed cameras are `Full`, the rest `Off`.
    ///
    /// `capturing in the background` is passed in rather than recomputed because it needs the
    /// plugin-published ceiling, which lives on the registry, and because the
    /// caller is already holding the answer.
    pub fn capture_state_with(&self, background_capturing: bool) -> CaptureState {
        if self.subscribers.load(Ordering::Acquire) == 0 {
            return CaptureState::Off;
        }
        if background_capturing {
            return CaptureState::Background;
        }
        // Displayed, but the promotion hasn't produced a keyframe yet: the
        // stream is live-but-not-yet-renderable, which is a different thing to
        // tell a consumer than "full".
        if self.ramping.load(Ordering::Acquire) {
            return CaptureState::Ramping;
        }
        CaptureState::Full
    }

    /// Mark this camera as promoted out of background capture: it is being displayed
    /// again, but nothing renderable has arrived yet. Cleared by the encode
    /// path once a keyframe is emitted.
    pub fn begin_ramp(&self) {
        self.ramping.store(true, Ordering::Release);
        self.request_keyframe();
    }

    /// Every delivery tier of this camera, Full first.
    pub fn tiers(&self) -> [&TierEncoder; 2] {
        [&self.full, &self.reduced]
    }

    pub fn tier(&self, tier: Tier) -> &TierEncoder {
        match tier {
            Tier::Full => &self.full,
            Tier::Reduced => &self.reduced,
        }
    }

    /**
     * Both tiers' track lists, always locked Full first. Adding, removing and
     * moving a track hold both, so a viewer leaving in the middle of a tier
     * switch can never be left fed by a tier after it unsubscribed.
     */
    pub async fn lock_tracks(
        &self,
    ) -> (
        tokio::sync::RwLockWriteGuard<'_, Vec<Weak<VideoTrack>>>,
        tokio::sync::RwLockWriteGuard<'_, Vec<Weak<VideoTrack>>>,
    ) {
        let full = self.full.tracks.write().await;
        let reduced = self.reduced.tracks.write().await;
        (full, reduced)
    }

    /**
     * Move `track` onto `to`'s live list from the other tier's. Returns false
     * when the other tier no longer feeds it (the viewer left), so nothing
     * moves.
     */
    pub async fn move_track(&self, track: &Arc<VideoTrack>, to: Tier) -> bool {
        let (mut full, mut reduced) = self.lock_tracks().await;
        let (from, dest) = match to {
            Tier::Full => (&mut *reduced, &mut *full),
            Tier::Reduced => (&mut *full, &mut *reduced),
        };
        let before = from.len();
        from.retain(|w| !w.upgrade().is_some_and(|t| Arc::ptr_eq(&t, track)));
        if from.len() == before {
            return false;
        }
        dest.push(Arc::downgrade(track));
        true
    }

    /// The tier currently sending to `track`, if this camera feeds it.
    pub async fn tier_of(&self, track: &Arc<VideoTrack>) -> Option<Tier> {
        for tier in self.tiers() {
            if tier.holds(track).await {
                return Some(tier.tier);
            }
        }
        None
    }

    /**
     * Move a viewer's track to `to`. The track keeps receiving from its
     * current tier until `to` produces a keyframe, then switches on that
     * keyframe (see `TierEncoder::take_pending`), so the viewer never gets a
     * frame it cannot decode. Returns false when this camera does not feed
     * the track. Asking for the tier it is already on cancels a pending move.
     */
    pub async fn set_track_tier(&self, track: &Arc<VideoTrack>, to: Tier) -> bool {
        /* Held across the check and the push, so a racing remove_track either
        runs first (and this finds nothing to move) or after (and forgets the
        pending entry). */
        let (full, reduced) = self.lock_tracks().await;
        let fed = |list: &Vec<Weak<VideoTrack>>| {
            list.iter()
                .any(|w| w.upgrade().is_some_and(|t| Arc::ptr_eq(&t, track)))
        };
        let current = if fed(&full) {
            Tier::Full
        } else if fed(&reduced) {
            Tier::Reduced
        } else {
            return false;
        };
        for tier in self.tiers() {
            tier.forget_pending(track).await;
        }
        if current != to {
            let dest = self.tier(to);
            dest.pending.write().await.push(Arc::downgrade(track));
            dest.request_keyframe();
        }
        drop((full, reduced));
        true
    }

    /// Ask every tier of this camera for an IDR, for an event every viewer
    /// shares (a promotion, a reattached ring). Each tier's `KeyframeGate`
    /// bounds them.
    pub fn request_keyframe(&self) {
        for tier in self.tiers() {
            tier.request_keyframe();
        }
    }

    /// Ask for an IDR from the tier feeding `track` only, for a request one
    /// viewer made (a PLI, a reconnect): the other tiers' viewers lost nothing.
    /// A track this camera does not feed asks every tier, which costs at most
    /// a wasted IDR.
    pub async fn request_keyframe_for(&self, track: &Arc<VideoTrack>) {
        for tier in self.tiers() {
            if tier.holds(track).await {
                tier.request_keyframe();
                return;
            }
        }
        self.request_keyframe();
    }

    /// The promotion completed: a keyframe went out, so the feed is renderable
    /// at full rate.
    pub fn finish_ramp(&self) {
        self.ramping.store(false, Ordering::Release);
    }

    /// Record a REMB bandwidth estimate from a subscriber. Identified
    /// by the receiving track's SSRC so per-peer estimates stay
    /// distinct. Recomputes `target_bitrate_bps` as the min across all
    /// known estimates so the encoder targets the slowest receiver.
    pub async fn record_bandwidth_estimate(&self, ssrc: u32, bps: u32) {
        let mut estimates = self.bandwidth_estimates.lock().await;
        estimates.insert(ssrc, bps);
        let min = estimates.values().copied().min().unwrap_or(0);
        self.target_bitrate_bps.store(min, Ordering::Release);
    }

    /// Forget estimates for an SSRC whose track has gone away (peer
    /// dropped). The consume loop will recompute the min on the next
    /// REMB packet; until then the stored target stays stale but the
    /// remaining peers' estimates dominate quickly.
    pub async fn forget_estimate(&self, ssrc: u32) {
        let mut estimates = self.bandwidth_estimates.lock().await;
        estimates.remove(&ssrc);
        let min = estimates.values().copied().min().unwrap_or(0);
        self.target_bitrate_bps.store(min, Ordering::Release);
    }

    /// Apply a SetDegrade request. Last-writer-wins: the level is a
    /// per-camera property (comms strength), so we store it directly
    /// rather than reduce across subscribers. No per-peer state means
    /// nothing to leak when a peer leaves — a departed peer's value is
    /// simply overwritten by the next subscriber's write.
    pub fn set_degrade(&self, level: f32) {
        self.effective_degrade
            .store(level.clamp(0.0, 1.0).to_bits(), Ordering::Release);
    }

    /// Snapshot of the current effective degrade level. Lock-free
    /// read for the per-frame encode path.
    pub fn current_degrade(&self) -> f32 {
        f32::from_bits(self.effective_degrade.load(Ordering::Acquire))
    }

    /// Current crew location (seat vs EVA) for a kerbal camera; `None` for
    /// part cameras. Cheap copy out of the interior-mutable cell.
    pub fn crew_location(&self) -> Option<CrewLocation> {
        *self.crew_location.lock().unwrap()
    }

    /// Notes the site key a frame was seen from; true when it differs from
    /// the last frame's, which is a camera network's cut. The first frame
    /// and a frame without a key are no cut.
    pub fn note_frame_site(&self, key: Option<&str>) -> bool {
        let Some(key) = key else { return false };
        let mut last = self.frame_site.lock().unwrap();
        let cut = last.as_deref().is_some_and(|k| k != key);
        if last.as_deref() != Some(key) {
            *last = Some(key.to_string());
        }
        cut
    }

    /// Notes whether a frame is withheld and its restart counter; true when
    /// it starts a run (`FrameRun`), and then every tier owes a keyframe.
    pub fn note_frame_run(&self, withheld: bool, restart: u32) -> bool {
        let starts = self.frame_run.lock().unwrap().note(withheld, restart);
        if starts {
            for tier in self.tiers() {
                tier.keyframe_gate.lock().unwrap().request_run_start();
            }
        }
        starts
    }

    /// Current published auto-track mode (lock-free read of the atomic mirror).
    pub fn track_mode(&self) -> TrackMode {
        match self.track_mode_bits.load(Ordering::Acquire) {
            1 => TrackMode::ActiveVessel,
            2 => TrackMode::Target,
            _ => TrackMode::None,
        }
    }

    /// Set the published track-mode mirror. `apply_track_target` calls this
    /// alongside writing `ControlState.track_mode` so the publish + flush
    /// sources stay in lockstep.
    fn set_track_mode_bits(&self, mode: TrackMode) {
        let bits = match mode {
            TrackMode::None => 0,
            TrackMode::ActiveVessel => 1,
            TrackMode::Target => 2,
        };
        self.track_mode_bits.store(bits, Ordering::Release);
    }

    pub fn camera_name(&self) -> String {
        self.names
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .0
            .clone()
    }

    pub fn vessel_name(&self) -> String {
        self.names
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .1
            .clone()
    }

    /// True when either name changed.
    fn set_names(&self, camera: String, vessel: String) -> bool {
        let next = (camera, vessel);
        let mut cur = self.names.lock().unwrap_or_else(|e| e.into_inner());
        if *cur == next {
            return false;
        }
        *cur = next;
        true
    }

    /// Overwrite the crew location on the live camera. Called by `rescan`
    /// when the plugin rewrites a kerbal manifest's `crew_location` across
    /// the seat<->EVA switch. Returns true when the value actually changed
    /// (the caller then marks the camera dirty to relabel subscribers).
    fn set_crew_location(&self, next: Option<CrewLocation>) -> bool {
        let mut cur = self.crew_location.lock().unwrap();
        if *cur == next {
            return false;
        }
        *cur = next;
        true
    }

    /// Record a consumer's reported display size (px) for auto-resolution,
    /// keyed by `peer_id`. A sub-2 report (a `display:none` / not-yet-laid-out
    /// tile reporting offsetWidth 0) is NO DEMAND, not a real 0x0 render
    /// target: drop the peer's entry so the sole-0x0-consumer case resolves to
    /// `None` (plugin default) rather than a 0x0 that could wedge the ring. A
    /// small but real box (a phone tile, a face cam) is kept as reported;
    /// `effective_render_size` raises the demand to an encodable size once it
    /// has the ring's shape, so a thin strip cannot inflate it.
    pub async fn record_display_size(&self, peer_id: u32, width: u32, height: u32) {
        let mut sizes = self.display_sizes.lock().await;
        if width < 2 || height < 2 {
            sizes.remove(&peer_id);
        } else {
            sizes.insert(peer_id, (width, height, Instant::now()));
        }
    }

    /// Forget a consumer's display size (on unsubscribe / disconnect / peer
    /// reap) so the MAX relaxes. Returns whether an entry was actually removed
    /// (so callers skip a redundant reflush). Idempotent — a second call, or
    /// one for a peer that never reported, returns false.
    /// The display area `peer_id` last reported for this camera, 0 if none.
    pub async fn display_area_for(&self, peer_id: u32) -> u64 {
        self.display_sizes
            .lock()
            .await
            .get(&peer_id)
            .map_or(0, |&(w, h, _)| w as u64 * h as u64)
    }

    pub async fn forget_display_size(&self, peer_id: u32) -> bool {
        self.display_sizes.lock().await.remove(&peer_id).is_some()
    }

    /// Set (or clear, with `None`) the operator `SetRenderSize` cap.
    pub async fn set_manual_render_cap(&self, cap: Option<(u32, u32)>) {
        *self.manual_render_cap.lock().await = cap;
    }

    /// Force (or release) this camera to the ring ceiling for one peer, keyed
    /// by `peer_id` (e.g. a full-resolution recording). OR-aggregated: see
    /// `forced_full_res`.
    pub async fn set_forced(&self, peer_id: u32, force: bool) {
        let mut forced = self.forced_full_res.lock().await;
        if force {
            forced.insert(peer_id);
        } else {
            forced.remove(&peer_id);
        }
    }

    /// Forget a peer's force and size hold (on unsubscribe / disconnect /
    /// peer reap) so each relaxes once no peer still holds it. Returns
    /// whether an entry was actually removed (so callers skip a redundant
    /// reflush).
    pub async fn forget_forced(&self, peer_id: u32) -> bool {
        let forced = self.forced_full_res.lock().await.remove(&peer_id);
        let held = self.size_holds.lock().await.remove(&peer_id);
        forced || held
    }

    /// Whether `peer_id` forces or holds this camera.
    pub async fn forced_or_held_by(&self, peer_id: u32) -> bool {
        self.forced_full_res.lock().await.contains(&peer_id)
            || self.size_holds.lock().await.contains(&peer_id)
    }

    /// Moves a departed peer's force and size hold onto the peer that resumed
    /// its client, keeping each only if the client still asks for it. The new
    /// entry goes in before the old one comes out, so a camera kept on both
    /// never reads as released. Returns whether either aggregate changed, so
    /// callers skip a redundant reflush.
    pub async fn hand_over(&self, from: u32, to: u32, keep_force: bool, keep_hold: bool) -> bool {
        async fn move_entry(
            set: &Mutex<std::collections::HashSet<u32>>,
            from: u32,
            to: u32,
            keep: bool,
        ) -> bool {
            let mut set = set.lock().await;
            let was_empty = set.is_empty();
            if set.contains(&from) && keep {
                set.insert(to);
            }
            set.remove(&from);
            was_empty != set.is_empty()
        }
        let force = move_entry(&self.forced_full_res, from, to, keep_force).await;
        let hold = move_entry(&self.size_holds, from, to, keep_hold).await;
        force || hold
    }

    /// Hold (or release) this camera's render size for one peer.
    pub async fn set_size_hold(&self, peer_id: u32, hold: bool) {
        let mut holds = self.size_holds.lock().await;
        if hold {
            holds.insert(peer_id);
        } else {
            holds.remove(&peer_id);
        }
    }

    /// The control state as the plugin should see it. A held camera carries
    /// the hold. A forced camera drops the viewer quality clamp: a
    /// full-resolution recording asked for the full size, which a preset
    /// another viewer picked for their own screen must not undercut. The
    /// stored clamp is kept and comes back once the force is released.
    pub async fn control_for_plugin(&self, state: &ControlState) -> ControlState {
        let mut out = state.clone();
        out.size_held = !self.size_holds.lock().await.is_empty();
        if !self.forced_full_res.lock().await.is_empty() {
            out.viewer_level = None;
        }
        out
    }

    /// Whether anyone is actually displaying this camera at size right now.
    /// `record_display_size` already drops sub-2px reports as "no demand", so a
    /// non-empty map means genuinely on screen somewhere. A forced feed (e.g. a
    /// full-resolution recording) counts as displayed even with no visible tile.
    ///
    /// This is background capture's discriminator: subscribed-and-displayed runs at the
    /// primary rate, subscribed-but-undisplayed runs background capture.
    pub async fn has_display_demand(&self) -> bool {
        if !self.forced_full_res.lock().await.is_empty() {
            return true;
        }
        !self.display_sizes.lock().await.is_empty()
    }

    /// Capture rate to ask the plugin for, given background capture ceiling the plugin
    /// published. `None` = the primary rate, which is both the displayed case
    /// and background capture-disabled case — so with background capture off this is always `None`
    /// and the plugin behaves exactly as it always has.
    pub async fn requested_capture_fps(&self, background_ceiling_fps: f32) -> Option<f32> {
        if background_ceiling_fps <= 0.0 || self.has_display_demand().await {
            return None;
        }
        Some(background_ceiling_fps)
    }

    /// Count the frames between two ring reads as captured. A zero `prev` is the
    /// first read since attach, which only sets the baseline: the ring may hold
    /// frames produced long before anyone was reading.
    pub fn note_ring_advance_at(&self, now: Instant, prev: u64, seq: u64) {
        if prev != 0 && seq > prev {
            self.capture_rate.record_at(now, seq - prev);
            self.send_tally.note_advance(seq - prev);
        }
    }

    pub fn note_ring_advance(&self, prev: u64, seq: u64) {
        self.note_ring_advance_at(Instant::now(), prev, seq);
    }

    /**
     * Start from the next frame the plugin captures. A camera nobody watched
     * was not read, so the frames it skipped are not owed to anyone, and the
     * plugin stops capturing an unwatched camera: whatever the ring still
     * holds was captured before the viewers left. Sending one of those first
     * would show a returning viewer the picture from before the gap, and its
     * old capture time would put the next frame the whole gap later on the
     * track's media clock, so the viewer's player would hold the fresh
     * frames back for it.
     */
    pub fn rebase_after_idle(&self) {
        self.last_sequence
            .store(self.ring.latest_sequence(), Ordering::Release);
    }

    pub fn note_frame_sent(&self) {
        self.sent_rate.record(1);
        self.send_tally.note_sent();
    }

    /// A keyframe went out at `now`, forced or periodic. It answers every
    /// request made before it and starts the gap.
    pub fn note_keyframe_sent(&self, tier: &TierEncoder, now: Instant) {
        self.keyframes_sent.fetch_add(1, Ordering::Relaxed);
        tier.keyframe_gate.lock().unwrap().note_sent(now);
    }

    pub fn note_keyframe_requests(&self, n: u64) {
        self.keyframe_requests_received
            .fetch_add(n, Ordering::Relaxed);
    }

    /// The per-dimension MAX display size held across consumers, aged from the
    /// newest report that set either dimension of it.
    pub async fn display_size_report_at(&self, now: Instant) -> Option<DisplaySizeReport> {
        let sizes = self.display_sizes.lock().await;
        let (width, height) = sizes
            .values()
            .map(|&(w, h, _)| (w, h))
            .reduce(|(aw, ah), (w, h)| (aw.max(w), ah.max(h)))?;
        let newest = sizes
            .values()
            .filter(|&&(w, h, _)| w == width || h == height)
            .map(|&(_, _, at)| at)
            .max()?;
        let age_ms = now.saturating_duration_since(newest).as_millis();
        Some(DisplaySizeReport {
            width,
            height,
            age_ms: u32::try_from(age_ms).unwrap_or(u32::MAX),
        })
    }

    /// The rate the plugin is pacing this camera to, derived from the control
    /// state it was last sent: 0 when not subscribed, otherwise the requested
    /// background rate or the primary rate, clamped the way `CapturePacing`
    /// clamps it (a request never exceeds the primary rate).
    pub fn target_capture_fps(&self, ctrl: &ControlState, primary_fps: f32) -> f32 {
        if !ctrl.subscribed || self.destroyed.load(Ordering::Acquire) {
            return 0.0;
        }
        match ctrl.capture_fps {
            Some(fps) => fps.clamp(0.0, primary_fps),
            None => primary_fps,
        }
    }

    pub async fn stats(&self, ctrl: &ControlState, primary_fps: f32) -> CameraStats {
        let now = Instant::now();
        CameraStats {
            target_capture_fps: self.target_capture_fps(ctrl, primary_fps),
            displayed: self.has_display_demand().await,
            capture_fps: self.capture_rate.rate_at(now),
            sent_fps: self.sent_rate.rate_at(now),
            keyframes_sent: self.keyframes_sent.load(Ordering::Relaxed),
            keyframe_requests_received: self.keyframe_requests_received.load(Ordering::Relaxed),
            display_size: self.display_size_report_at(now).await,
        }
    }

    /// Effective render size = min(demand, manual cap) at the ring's aspect,
    /// raised to `MIN_ENCODE_DIMENSION` on both sides, clamped to the ring's
    /// max dims and aligned as `aligned_cover` describes. Demand is normally the auto MAX-
    /// across-consumers display size; while ANY peer forces this camera (see
    /// `forced_full_res`), demand is instead the ring ceiling, so a forced feed
    /// sizes up regardless of what's actually being displayed. `None` when
    /// there is neither a consumer demand nor a manual cap nor a force: the
    /// plugin then falls back to its settings.cfg default. This is what gets
    /// written into `ControlState.width/height`; the plugin's adaptive-shed
    /// min() still rides underneath (untouched by force).
    pub async fn effective_render_size(&self) -> Option<(u32, u32)> {
        let auto = if !self.forced_full_res.lock().await.is_empty() {
            Some((self.max_width, self.max_height))
        } else {
            let sizes = self.display_sizes.lock().await;
            sizes
                .values()
                .map(|&(w, h, _)| (w, h))
                .reduce(|(aw, ah), (w, h)| (aw.max(w), ah.max(h)))
        };
        let cap = *self.manual_render_cap.lock().await;
        let (mw, mh) = (self.max_width, self.max_height);
        let combined = match (auto, cap) {
            (Some(a), Some(c)) => {
                let (aw, ah) = cover_at_aspect(a, mw, mh);
                Some(fit_within(aw, ah, c.0, c.1))
            }
            (Some(a), None) => Some(cover_at_aspect(a, mw, mh)),
            (None, Some(c)) => Some(fit_within(mw as f64, mh as f64, c.0, c.1)),
            (None, None) => None,
        };
        combined.map(|(w, h)| {
            let (w, h) = raise_to_encodable(w, h);
            let (w, h) = fit_within(w, h, mw, mh);
            /* A cap limits the rounding too, unless the encoder's minimum has
            already lifted the size past it. */
            let limit = match cap {
                Some((cw, ch)) if w <= cw as f64 + 0.5 && h <= ch as f64 + 0.5 => {
                    (mw.min(cw), mh.min(ch))
                }
                _ => (mw, mh),
            };
            aligned_cover((w, h), limit, mw as f64 / mh as f64)
        })
    }
}

/**
 * One delivery tier's encoder for a camera and the viewer tracks it feeds.
 * Each tier keeps its own session, keyframe gap and hardware health, so one
 * tier's keyframes and failures never reach another tier's viewers.
 */
pub struct TierEncoder {
    pub tier: Tier,
    /// Lazy: created on the first frame this tier encodes, so the encoder
    /// sees the actual frame dimensions. Closed and reinitialised when they
    /// change (the plugin's adaptive downscale path triggers this).
    pub encoder: Mutex<Option<Box<dyn EncoderBackend>>>,
    /// Dimensions and bitrate the current session was initialised with; all 0
    /// when no session is running.
    pub encoder_width: AtomicU32,
    pub encoder_height: AtomicU32,
    pub encoder_bitrate: AtomicU32,
    /// Consecutive encode() failures. Reset on success; at the consume
    /// loop's threshold the session is dropped so the next frame
    /// reinitialises it, instead of a wedged session stalling its viewers.
    pub encode_failure_streak: AtomicU32,
    /// Hardware sessions that stay silent or keep failing strike toward
    /// pinning this tier to the software fallback. Only touched under the
    /// encoder lock, never across an await.
    pub session_health: std::sync::Mutex<SessionHealth>,
    /// Pending forced-IDR request and when this tier last produced one.
    pub keyframe_gate: std::sync::Mutex<KeyframeGate>,
    /// One `VideoTrack` per viewer slot this tier feeds. Weak refs so a
    /// dropped peer's tracks go stale and are pruned on the next fan-out.
    pub tracks: RwLock<Vec<Weak<VideoTrack>>>,
    /// Tracks moving to this tier from another, still fed by the other until
    /// this tier's next keyframe.
    pub pending: RwLock<Vec<Weak<VideoTrack>>>,
    /// Frames offered to this tier, for tiers that encode only some of them.
    pub offered: AtomicU64,
    /// Since when this tier has had nobody to send to.
    pub idle_since: std::sync::Mutex<Option<Instant>>,
    /// Reused buffer for this tier's downscaled copy of each frame.
    pub scratch: Mutex<Vec<u8>>,
}

impl TierEncoder {
    pub fn new(tier: Tier) -> Self {
        Self {
            tier,
            encoder: Mutex::new(None),
            encoder_width: AtomicU32::new(0),
            encoder_height: AtomicU32::new(0),
            encoder_bitrate: AtomicU32::new(0),
            encode_failure_streak: AtomicU32::new(0),
            session_health: std::sync::Mutex::new(SessionHealth::new()),
            keyframe_gate: std::sync::Mutex::new(KeyframeGate::default()),
            tracks: RwLock::new(Vec::new()),
            pending: RwLock::new(Vec::new()),
            offered: AtomicU64::new(0),
            idle_since: std::sync::Mutex::new(None),
            scratch: Mutex::new(Vec::new()),
        }
    }

    /// Drop the tracks and pending moves whose viewer has gone, returning how
    /// many live tracks that was so the caller can release them.
    pub async fn prune_dead(&self) -> usize {
        self.pending.write().await.retain(|w| w.strong_count() > 0);
        let mut tracks = self.tracks.write().await;
        let before = tracks.len();
        tracks.retain(|w| w.strong_count() > 0);
        before - tracks.len()
    }

    /// Whether this tier has anyone to encode for: a track it feeds, or one
    /// waiting to move onto it.
    pub async fn wanted(&self) -> bool {
        let live = |list: &Vec<Weak<VideoTrack>>| list.iter().any(|w| w.strong_count() > 0);
        live(&*self.tracks.read().await) || live(&*self.pending.read().await)
    }

    async fn forget_pending(&self, track: &Arc<VideoTrack>) {
        self.pending
            .write()
            .await
            .retain(|w| w.upgrade().is_some_and(|t| !Arc::ptr_eq(&t, track)));
    }

    /**
     * Take every track waiting to move onto this tier. Called by the encode
     * path when this tier has a keyframe in hand, so the moved tracks' first
     * frame from it is that keyframe.
     */
    pub async fn take_pending(&self) -> Vec<Arc<VideoTrack>> {
        std::mem::take(&mut *self.pending.write().await)
            .into_iter()
            .filter_map(|w| w.upgrade())
            .collect()
    }

    pub fn request_keyframe(&self) {
        self.keyframe_gate.lock().unwrap().request();
    }

    /// Whether this tier's next encode should force an IDR, consuming the
    /// request. Promotion needs it: background capture's periodic IDR is
    /// counted in ENCODED FRAMES (`fps * 2`), so at 1fps the next natural
    /// keyframe can be ~60s away and a promoted camera would sit unrenderable
    /// until then. A request inside the gap stays pending for a later encode.
    pub fn take_keyframe_request(&self, now: Instant) -> bool {
        self.keyframe_gate.lock().unwrap().take(now)
    }

    pub async fn holds(&self, track: &Arc<VideoTrack>) -> bool {
        self.tracks
            .read()
            .await
            .iter()
            .any(|w| w.upgrade().is_some_and(|t| Arc::ptr_eq(&t, track)))
    }
}

/// Least time between two keyframes one camera produces. An IDR from the
/// per-camera encoder reaches every viewer of that camera as a burst of
/// packets, so without a gap a few lossy viewers asking at once would make a
/// storm of them that causes more loss.
pub const MIN_KEYFRAME_GAP: Duration = Duration::from_millis(1000);

/**
 * Debounces one camera's keyframe requests without ever dropping one: a
 * request inside `MIN_KEYFRAME_GAP` of the last keyframe stays pending and is
 * served by the first encode after the gap ends, or answered sooner by any
 * keyframe the encoder produces on its own.
 */
#[derive(Debug, Default)]
pub struct KeyframeGate {
    wanted: bool,
    /// The request is for the start of a run (see `FrameRun`).
    run: bool,
    last: Option<Instant>,
    /// When a run start last skipped the gap.
    last_run: Option<Instant>,
}

impl KeyframeGate {
    pub fn request(&mut self) {
        self.wanted = true;
    }

    /// A keyframe for the start of a run, which skips a gap begun by any
    /// other keyframe. Run starts come from the game, not from viewers, but
    /// one that comes too soon after the last still waits out the gap.
    pub fn request_run_start(&mut self) {
        self.wanted = true;
        self.run = true;
    }

    pub fn pending(&self) -> bool {
        self.wanted
    }

    /// Whether to force an IDR now. A forced one starts the gap at once,
    /// since a pipelined hardware encoder may emit it a frame later.
    pub fn take(&mut self, now: Instant) -> bool {
        let gap_open = self
            .last
            .is_none_or(|last| now.saturating_duration_since(last) >= MIN_KEYFRAME_GAP);
        let run_open = self.run
            && self
                .last_run
                .is_none_or(|last| now.saturating_duration_since(last) >= MIN_KEYFRAME_GAP);
        if !self.wanted || !(gap_open || run_open) {
            return false;
        }
        if self.run {
            self.last_run = Some(now);
        }
        self.wanted = false;
        self.run = false;
        self.last = Some(now);
        true
    }

    pub fn note_sent(&mut self, now: Instant) {
        self.wanted = false;
        self.run = false;
        self.last = Some(now);
    }
}

/**
 * Notices where a camera's frames begin a new run of pictures: the first
 * picture after withheld frames, and the first frame of a restart. A viewer
 * may drop withheld frames, or everything before a restart, so the frames
 * after them are deltas it has nothing to decode against.
 */
#[derive(Debug, Default)]
pub struct FrameRun {
    seen: bool,
    withheld: bool,
    restart: u32,
}

impl FrameRun {
    /// Notes a frame; true when it starts a run. A camera's first frame does
    /// not, since its encoder opens with a keyframe.
    pub fn note(&mut self, withheld: bool, restart: u32) -> bool {
        let starts = self.seen && !withheld && (self.withheld || restart != self.restart);
        self.seen = true;
        self.withheld = withheld;
        self.restart = restart;
        starts
    }
}

/// How long a lower render size must stay wanted before the camera shrinks to
/// it. Every size change restarts the camera's one encoder for all its viewers,
/// so a viewer flicking a tile to another feed and back must not cost the
/// others two restarts. A rise still applies at once.
pub const SHRINK_HOLD: Duration = Duration::from_secs(10);

/**
 * Delays a camera's render size shrinking until the lower demand has held for
 * `SHRINK_HOLD`. Tracks the size last written for the plugin; a size that is
 * no bigger on either side (or no demand at all) starts the clock, and a
 * return to the written size or above stops it, so a brief dip never reaches
 * the encoder.
 */
#[derive(Debug, Default, Clone, Copy)]
pub struct ShrinkDelay {
    applied: Option<(u32, u32)>,
    lower_since: Option<Instant>,
}

impl ShrinkDelay {
    /// The size to write for `target` at `now`. `immediate` applies a shrink
    /// at once, for an explicit choice such as the operator's manual cap.
    pub fn settle(
        &mut self,
        target: Option<(u32, u32)>,
        now: Instant,
        immediate: bool,
    ) -> Option<(u32, u32)> {
        let lowers = match (self.applied, target) {
            (Some((aw, ah)), Some((tw, th))) => tw <= aw && th <= ah && (tw, th) != (aw, ah),
            (Some(_), None) => true,
            _ => false,
        };
        if lowers && !immediate {
            let since = *self.lower_since.get_or_insert(now);
            if now.saturating_duration_since(since) < SHRINK_HOLD {
                return self.applied;
            }
        }
        self.applied = target;
        self.lower_since = None;
        target
    }

    /// Whether a held shrink is due at `now`.
    pub fn due(&self, now: Instant) -> bool {
        self.lower_since
            .is_some_and(|since| now.saturating_duration_since(since) >= SHRINK_HOLD)
    }
}

/* The configured capture size fixes a feed's shape; viewers only scale or crop
it. Demand becomes the smallest picture at the max_width:max_height aspect
that covers the requested box, so a viewer that crops still gets enough
pixels, and a box-shaped report from an older client cannot reshape the
stream for everyone. */
fn cover_at_aspect((w, h): (u32, u32), max_w: u32, max_h: u32) -> (f64, f64) {
    if max_w == 0 || max_h == 0 {
        return (w as f64, h as f64);
    }
    let aspect = max_w as f64 / max_h as f64;
    let width = (w as f64).max(h as f64 * aspect);
    (width, width / aspect)
}

/// Scale `(w, h)` up uniformly, keeping its aspect, until neither side is under
/// `MIN_ENCODE_DIMENSION`. Only a ring smaller than that can bring it back under.
fn raise_to_encodable(w: f64, h: f64) -> (f64, f64) {
    if w <= 0.0 || h <= 0.0 {
        return (w, h);
    }
    let min = MIN_ENCODE_DIMENSION as f64;
    let scale = (min / w).max(min / h).max(1.0);
    (w * scale, h * scale)
}

/// Scale `(w, h)` down uniformly, keeping its aspect, until it fits `limit_w` x `limit_h`.
fn fit_within(w: f64, h: f64, limit_w: u32, limit_h: u32) -> (f64, f64) {
    if w <= 0.0 || h <= 0.0 {
        return (w, h);
    }
    let scale = (limit_w as f64 / w).min(limit_h as f64 / h).min(1.0);
    (w * scale, h * scale)
}

/// Registry of cameras. Owns the rescan logic that discovers new rings
/// and forgets dead ones. Also caches the last-seen global status snapshot
/// from the plugin so the consume loop can diff against it.
pub struct CameraRegistry {
    shm_dir: PathBuf,
    pub cameras: RwLock<HashMap<u32, Arc<CameraState>>>,
    last_status: Mutex<Option<GlobalStatusFile>>,
    /// Per-consumer background-capture ("background capture") requests, keyed by `peer_id`.
    /// MAX-aggregated: background capture runs at the highest rate anyone asked for.
    ///
    /// Global rather than per-camera because it is a statement about how much
    /// background cost to spend, not about one camera. Entries MUST be dropped
    /// on disconnect and on peer reap — the identical per-peer-max shape leaked
    /// in v1.6.3, where a departed peer's degrade stayed latched forever and
    /// only a KSP restart cleared it, because the forget path ran after the
    /// bindings it iterated had already been taken.
    background_requests: Mutex<std::collections::HashMap<u32, f32>>,
    /// Last-seen value of the `global.inflight` file, cached so the consume
    /// loop broadcasts `scene-state-changed` only when the flag flips.
    last_in_flight: Mutex<Option<bool>>,
    /// Last `global.sites.json` read, so a change is broadcast once and a
    /// connecting peer is primed with it.
    last_sites: Mutex<Option<SiteCatalogPayload>>,
    /// The camera networks last read and the request outcomes already sent.
    networks_seen: Mutex<NetworksSeen>,
    /// Capped ring of every distinct `global.status.json` snapshot seen
    /// since the last `reset_run_logs()`. Powers the harness's
    /// `GET /dumpLogs` endpoint so perf runs can replay the full
    /// kspFps / shedLevel / per-camera-render-size timeline without
    /// polling during the measurement window.
    ///
    /// We dedupe on whole-struct equality so re-reads between plugin
    /// writes (the consume loop polls faster than the plugin writes)
    /// don't produce duplicate entries. Cap is generous (12k = ~3.5h
    /// at 1Hz) so a full test never overflows; in practice the harness
    /// resets before each run.
    status_log: Mutex<std::collections::VecDeque<StatusLogEntry>>,
    /// `Instant` anchor for `StatusLogEntry::t_ms`. Set at registry
    /// construction so timestamps are relative to sidecar startup —
    /// not wall-clock, immune to NTP slews mid-run.
    epoch: Instant,
    /// Profiling override: when true, every live camera is kept
    /// `subscribed` (so the plugin renders + reports telemetry) even with
    /// no peer attached. Lets `POST /profile/render` exercise the real
    /// per-camera render/readback cost from any scene without a streaming
    /// client. Render-only by design — no peer means no tracks, so the
    /// consume loop never encodes; we measure the plugin's KSP-frametime
    /// cost cleanly, not the sidecar encode path.
    force_render: AtomicBool,
    /// Move a slow viewer's feeds onto the lighter stream automatically
    /// (`--lighter-streams-for-slow-viewers`). Off: the tier detector only
    /// logs what it would do.
    lighter_streams: AtomicBool,
    /*
     * Monotonic sequence counter for global.control.json writes. Seeded on
     * the first write from the on-disk file (max(on-disk seq, 0) + 1) so a
     * restarted sidecar doesn't re-issue a seq the plugin has already seen.
     * Subsequent writes bump atomically so concurrent peer handlers compose.
     */
    global_control_seq: AtomicU64,
    /// The sidecar's copy of `global.commands.json`. Held across the whole
    /// append and file write, so two requests can never land out of order.
    command_queue: Mutex<CommandQueue>,
    /// Bumped after every write of `global.commands.json`; the plugin
    /// watches it to read the file on the next frame. Opened on first write.
    command_signal: std::sync::Mutex<Option<ChangeSignal>>,
    /// Set once an open failure has been logged, so a rings dir that stays
    /// unwritable warns once rather than on every request.
    command_signal_warned: AtomicBool,
    /// Every browser client's anchors, written into `global.commands.json`
    /// whole on each change. Peer-scoped like the display sizes: cleared on
    /// graceful disconnect and in the dead-peer reaper.
    anchors: Mutex<AnchorTable>,
    /// How many times each flight id has been attached this session. Outlives
    /// the camera's entry, so a camera that leaves and comes back still gets
    /// an attach number it never had before.
    attach_counts: std::sync::Mutex<HashMap<u32, u32>>,
    /// Drawn once per process and folded into each client's anchor owner, so
    /// a restarted sidecar's peer 1 is never taken for the last one's.
    anchor_boot: u32,
    /// Cameras whose sidecar-side state (e.g. viewer quality preset)
    /// changed and needs a `camera-state-changed` broadcast to EVERY
    /// connected peer. The plugin-status diff in `poll_status` can't see
    /// these (they live in the sidecar's own `ControlState`, and the
    /// effective render dims may not move at all when a preset lands
    /// while shed already holds the camera lower), so the consume loop
    /// drains this set each tick and broadcasts directly.
    dirty_cameras: Mutex<std::collections::HashSet<u32>>,
    /// The client each live peer named in `Resume`, keyed by `peer_id`.
    peer_clients: Mutex<HashMap<u32, String>>,
    /// Clients whose connection went while they forced or held a camera:
    /// their old `peer_id`, whose entries stay in place, and when those are
    /// released unless the client resumes first.
    departed_clients: Mutex<HashMap<String, (u32, Instant)>>,
}

const STATUS_LOG_CAP: usize = 12_288;

/// How long a departed client's force and size holds outlive its connection,
/// waiting for it to `Resume`, so a recorded camera never resizes while the
/// client reconnects. Counted from the reap, which is never before the client
/// last heard from this connection, where the client's 25 s recorder grace
/// starts: any reconnect the client still records through finds its holds
/// kept.
pub const RESUME_GRACE: Duration = Duration::from_secs(30);

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct StatusLogEntry {
    /// Monotonic sidecar timestamp (millis since the sidecar's first
    /// status read). Stable across the test window even if wall-clock
    /// shifts; doesn't try to encode KSP mission time.
    pub t_ms: u64,
    pub status: GlobalStatusFileExport,
}

/// Public re-export of the on-disk status shape so external consumers
/// (the harness) can deserialize each `/dumpLogs` entry without
/// depending on internal field privacy. Same shape as the on-disk
/// `global.status.json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GlobalStatusFileExport {
    pub ksp_fps: f32,
    pub shed_level: u32,
    #[serde(default)]
    pub cameras: Vec<PerCameraStatusExport>,
    #[serde(default)]
    pub throttle_main_screen: bool,
    #[serde(default)]
    pub capture_ut: Option<f64>,
    #[serde(default)]
    pub capture_epoch: Option<u32>,
    #[serde(default)]
    pub time_warp_rate: Option<f64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PerCameraStatusExport {
    pub flight_id: u32,
    pub render_width: u32,
    pub render_height: u32,
    pub operator_width: u32,
    pub operator_height: u32,
    #[serde(default)]
    pub layers: Vec<Layer>,
    #[serde(default)]
    pub operator_layers: Vec<Layer>,
    #[serde(default)]
    pub fov: f32,
    #[serde(default)]
    pub pan_yaw: f32,
    #[serde(default)]
    pub pan_pitch: f32,
}

/* Whether a live zoom limit moved enough to tell clients: the optics floor
 * follows the aim's elevation, so it drifts a little on every status write. */
fn fov_limit_moved(was: Option<f32>, now: Option<f32>) -> bool {
    match (was, now) {
        (Some(a), Some(b)) => (a - b).abs() > 0.01 * a.abs().max(b.abs()),
        (a, b) => a != b,
    }
}

/* Whether the field of view moved enough to tell clients: a hundredth of a
 * degree on a wide lens, and half a percent where that would swallow the
 * whole of a narrow one's range. */
fn fov_moved(was: f32, now: f32) -> bool {
    (was - now).abs() > 0.01_f32.min(0.005 * was.abs().max(now.abs()))
}

/* The zoom limits the plugin reported live, each where usable, else the manifest's. */
fn live_fov_limits(min: Option<f32>, max: Option<f32>, cam: &CameraState) -> (f32, f32) {
    let usable = |f: Option<f32>| f.filter(|f| f.is_finite() && *f > 0.0);
    (
        usable(min).unwrap_or(cam.fov_min),
        usable(max).unwrap_or(cam.fov_max),
    )
}

/* The plugin's live FoV when it reported a usable one, else the manifest default. */
fn effective_fov(live: Option<f32>, default: f32) -> f32 {
    live.filter(|f| f.is_finite() && *f > 0.0)
        .unwrap_or(default)
}

impl From<&GlobalStatusFile> for GlobalStatusFileExport {
    fn from(s: &GlobalStatusFile) -> Self {
        Self {
            ksp_fps: s.ksp_fps,
            shed_level: s.shed_level,
            cameras: s
                .cameras
                .iter()
                .map(|c| PerCameraStatusExport {
                    flight_id: c.flight_id,
                    render_width: c.render_width,
                    render_height: c.render_height,
                    operator_width: c.operator_width,
                    operator_height: c.operator_height,
                    layers: c.layers.clone(),
                    operator_layers: c.operator_layers.clone(),
                    fov: c.fov,
                    pan_yaw: c.pan_yaw,
                    pan_pitch: c.pan_pitch,
                })
                .collect(),
            throttle_main_screen: s.throttle_main_screen,
            capture_ut: s.capture_ut,
            capture_epoch: s.capture_epoch,
            time_warp_rate: s.time_warp_rate,
        }
    }
}

/* On-disk shape written by `write_global_control`. */
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct GlobalControlFile {
    throttle_main_screen: bool,
    seq: u64,
}

/* Remove destroyed entries whose destruction has been broadcast, returning
their ids. A tombstone first seen this tick is kept so its SIGNAL LOST
notification still goes out. */
fn prune_acknowledged_tombstones(cameras: &mut HashMap<u32, Arc<CameraState>>) -> Vec<u32> {
    let mut pruned = Vec::new();
    cameras.retain(|id, cam| {
        let stale = cam.destroyed.load(Ordering::Acquire)
            && cam.destruction_broadcast_sent.load(Ordering::Acquire);
        if stale {
            pruned.push(*id);
        }
        !stale
    });
    for id in &pruned {
        info!(flight_id = id, "destroyed camera tombstone pruned");
    }
    pruned
}

impl CameraRegistry {
    pub fn new(shm_dir: PathBuf) -> Self {
        Self {
            shm_dir,
            cameras: RwLock::new(HashMap::new()),
            last_status: Mutex::new(None),
            background_requests: Mutex::new(std::collections::HashMap::new()),
            last_in_flight: Mutex::new(None),
            last_sites: Mutex::new(None),
            networks_seen: Mutex::new(NetworksSeen::default()),
            status_log: Mutex::new(std::collections::VecDeque::new()),
            epoch: Instant::now(),
            force_render: AtomicBool::new(false),
            lighter_streams: AtomicBool::new(false),
            global_control_seq: AtomicU64::new(0),
            command_queue: Mutex::new(CommandQueue::default()),
            command_signal: std::sync::Mutex::new(None),
            command_signal_warned: AtomicBool::new(false),
            anchors: Mutex::new(AnchorTable::default()),
            attach_counts: std::sync::Mutex::new(HashMap::new()),
            anchor_boot: boot_nonce(),
            dirty_cameras: Mutex::new(std::collections::HashSet::new()),
            peer_clients: Mutex::new(HashMap::new()),
            departed_clients: Mutex::new(HashMap::new()),
        }
    }

    /// The owner tag the plugin reports a client's anchor results under.
    pub fn anchor_owner(&self, peer_id: u32) -> String {
        peer_owner(self.anchor_boot, peer_id)
    }

    /// The shm directory the plugin writes rings + `global.status.json` into.
    /// Used by `GET /profile` to serve the latest telemetry snapshot.
    pub fn shm_dir(&self) -> &std::path::Path {
        self.shm_dir.as_path()
    }

    /// Fresh read of `global.inflight` (no caching). Used to prime a
    /// connecting peer on Hello.
    pub async fn read_in_flight(&self) -> Option<bool> {
        let path = self.shm_dir.join(INFLIGHT_FILE);
        match tokio::fs::read_to_string(&path).await {
            Ok(body) => parse_in_flight(&body),
            Err(_) => None,
        }
    }

    /// Poll `global.inflight`, diffing against the cached value. Returns
    /// `Some(new)` only when the flag changed (including the first
    /// observation), so the consume loop broadcasts only on change.
    pub async fn poll_in_flight(&self) -> Option<bool> {
        let current = self.read_in_flight().await;
        let mut last = self.last_in_flight.lock().await;
        if *last != current {
            *last = current;
            return current;
        }
        None
    }

    /// Poll `global.sites.json`. Returns the catalog when it differs from
    /// the last one read, the first read included. A missing or partial file
    /// keeps the last catalog, since the plugin writes it only on change.
    pub async fn poll_sites(&self) -> Option<SiteCatalogPayload> {
        let path = self.shm_dir.join(SITES_FILE);
        let bytes = tokio::fs::read(&path).await.ok()?;
        let parsed: SiteCatalogPayload = match serde_json::from_slice(&bytes) {
            Ok(p) => p,
            Err(e) => {
                warn!(error = %e, "ground station list parse failed");
                return None;
            }
        };
        let mut last = self.last_sites.lock().await;
        if last.as_ref() == Some(&parsed) {
            return None;
        }
        *last = Some(parsed.clone());
        Some(parsed)
    }

    /// The catalog last read, to prime a connecting peer; `None` until the
    /// plugin has listed its stations.
    pub async fn last_sites(&self) -> Option<SiteCatalogPayload> {
        self.last_sites.lock().await.clone()
    }

    /// Poll `global.networks.json` for changed definitions and new request
    /// outcomes. A missing or partial file brings nothing; the last
    /// definitions stay for new peers.
    pub async fn poll_networks(&self) -> NetworksNews {
        let path = self.shm_dir.join(NETWORKS_FILE);
        let Ok(bytes) = tokio::fs::read(&path).await else {
            return NetworksNews::default();
        };
        let file: NetworksFile = match serde_json::from_slice(&bytes) {
            Ok(f) => f,
            Err(e) => {
                warn!(error = %e, "camera network file parse failed");
                return NetworksNews::default();
            }
        };
        let mut seen = self.networks_seen.lock().await;
        let mut news = NetworksNews::default();
        let defs = NetworkDefinitionsPayload {
            networks: file.networks,
            editable: file.editable,
            networks_omitted: None,
        };
        if seen.definitions.as_ref() != Some(&defs) {
            seen.definitions = Some(defs.clone());
            news.definitions = Some(defs);
        }
        let first = seen.results.is_none();
        let now = unix_ms();
        let sent = seen.results.get_or_insert_with(Default::default);
        for FileResult { result: r, at_ms } in file.results {
            let key = outcome_key(&r.token, at_ms);
            if sent.contains(&key) {
                continue;
            }
            /* On the first read only outcomes from the last moments are news. */
            let recent = at_ms.is_some_and(|at| now.saturating_sub(at) <= RECENT_RESULT_MS);
            sent.push_back(key);
            if first && !recent {
                continue;
            }
            news.results.push(r);
        }
        while sent.len() > SEEN_RESULTS_KEPT {
            sent.pop_front();
        }
        news
    }

    /// The definitions last read, to prime a connecting peer.
    pub async fn last_networks(&self) -> Option<NetworkDefinitionsPayload> {
        self.networks_seen.lock().await.definitions.clone()
    }

    /*
     * Last-seen global settings snapshot from global.status.json, as the
     * wire payload. Throttle defaults to `false` and the capture clock to
     * `None` when no status has been received yet (plugin hasn't written).
     * Used by the Hello path to prime a freshly-connected peer.
     */
    pub async fn last_settings(&self) -> SettingsStatePayload {
        self.last_status
            .lock()
            .await
            .as_ref()
            .map(settings_from_status)
            .unwrap_or(SettingsStatePayload {
                throttle_main_screen: false,
                capture_ut: None,
                capture_epoch: None,
                time_warp_rate: None,
                lens_levels: None,
            })
    }

    /// Profiling override (see the field). `POST /profile/render` toggles it.
    pub fn set_force_render(&self, on: bool) {
        self.force_render.store(on, Ordering::Release);
    }

    pub fn force_render(&self) -> bool {
        self.force_render.load(Ordering::Acquire)
    }

    pub fn set_lighter_streams(&self, on: bool) {
        self.lighter_streams.store(on, Ordering::Release);
    }

    pub fn lighter_streams(&self) -> bool {
        self.lighter_streams.load(Ordering::Acquire)
    }

    /// Per-tick subscription bookkeeping: the flag follows the viewer count, so
    /// a camera that has lost its last peer-track is flushed `subscribed=false`
    /// and the plugin sleeps it, and one with a viewer is flushed
    /// `subscribed=true`. The wake repairs a release that read zero viewers just
    /// as another viewer bound and then slept the camera under it; that viewer
    /// has no reason to subscribe again, so the feed would stay silent. Under
    /// the force-render profiling override, every live camera is instead kept
    /// `subscribed=true` so it renders without a peer. `set_subscribed` is
    /// idempotent (no flush without a transition), so calling this each consume
    /// tick is cheap.
    pub async fn refresh_idle_subscriptions(&self, cameras: &[Arc<CameraState>]) {
        let force = self.force_render();
        for cam in cameras {
            if cam.destroyed.load(Ordering::Acquire) {
                continue;
            }
            let viewers = cam.subscribers.load(Ordering::Acquire);
            let woken = self
                .set_subscribed(cam.flight_id, force || viewers > 0)
                .await;
            if woken && viewers > 0 {
                info!(
                    flight_id = cam.flight_id,
                    viewers, "camera with viewers was asleep, woke it"
                );
            }
        }
    }

    /// Clear the run-logs ring. The harness fires `POST /dumpLogs/reset`
    /// at the start of each run so it gets a clean window unaffected by
    /// pre-run sidecar warmup.
    pub async fn reset_run_logs(&self) {
        self.status_log.lock().await.clear();
    }

    /// Snapshot of every buffered status entry since the last reset.
    /// The harness fires `GET /dumpLogs` after `[BASELINE-DONE]` and
    /// writes the result alongside the Telemachus / kOS log slices.
    pub async fn dump_run_logs(&self) -> Vec<StatusLogEntry> {
        self.status_log.lock().await.iter().cloned().collect()
    }

    /// Walk `shm_dir`, attach any new `<flight_id>.ring` files, poll
    /// info.json for existing cameras (to catch `lifecycle: "destroyed"`
    /// tombstones written by the plugin), and drop rings that have
    /// disappeared under normal teardown. Tolerant of the directory not
    /// yet existing — the plugin may not have created it.
    ///
    /// Returns the tick's membership churn. `newly_destroyed` drives the
    /// destroyed-camera broadcast + `acknowledge_destruction`; `attached`
    /// and `removed` let the consume loop resync long-lived peers across
    /// a KSP scene change (the sidecar persists for the whole game
    /// session, so a flight exit/re-entry shows up here as every ring
    /// disappearing and then reappearing).
    pub async fn rescan(&self) -> RescanOutcome {
        let mut found: HashMap<u32, PathBuf> = HashMap::new();
        let mut entries = match tokio::fs::read_dir(&self.shm_dir).await {
            Ok(e) => e,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return RescanOutcome::default(),
            Err(e) => {
                warn!(dir = %self.shm_dir.display(), error = %e, "rescan read_dir failed");
                return RescanOutcome::default();
            }
        };
        while let Ok(Some(entry)) = entries.next_entry().await {
            let path = entry.path();
            if path.extension().and_then(|s| s.to_str()) != Some("ring") {
                continue;
            }
            let stem = match path.file_stem().and_then(|s| s.to_str()) {
                Some(s) => s,
                None => continue,
            };
            if let Ok(id) = stem.parse::<u32>() {
                found.insert(id, path);
            }
        }

        let mut cameras = self.cameras.write().await;

        // --- Step 1: poll info.json for EXISTING cameras to catch destroyed
        // tombstones BEFORE the ring-disappearance retain runs.
        //
        // Ordering from the protocol doc:
        //   plugin writes `lifecycle: "destroyed"` → closes ring → deletes ring file
        //
        // The ring file is gone by the time we see it. If we checked ring
        // existence first, we'd drop the camera silently without ever reading
        // the tombstone. Re-reading info.json for every known camera at ~1Hz
        // is cheap (6 files, ~200 bytes each).
        let mut newly_destroyed: Vec<u32> = Vec::new();
        // Cameras whose crew_location or names changed this pass, marked dirty
        // after the loop so subscribers get a fresh camera-state-changed.
        let mut relabeled: Vec<u32> = Vec::new();
        for (id, cam) in cameras.iter() {
            if cam.destroyed.load(Ordering::Acquire) {
                // Already flagged — check if broadcast is still pending.
                if !cam.destruction_broadcast_sent.load(Ordering::Acquire) {
                    newly_destroyed.push(*id);
                }
                continue;
            }
            let manifest = read_manifest(&self.shm_dir, *id).await;
            if manifest.lifecycle == CameraLifecycle::Destroyed {
                cam.destroyed.store(true, Ordering::Release);
                warn!(
                    flight_id = id,
                    part_title = %cam.part_title,
                    "camera part destroyed — stopping encode, notifying peers",
                );
                newly_destroyed.push(*id);
                continue;
            }
            // A kerbal's feed reuses one ring across the seat<->EVA switch, so
            // no fresh attach fires; pick up a live crew_location flip from the
            // manifest (the plugin rewrites it on the switch) and update the
            // existing CameraState in place. Scoped to kerbal cameras: part
            // manifests never carry the field, and the manifest read above
            // already happened for destroyed detection, so this adds no extra
            // I/O.
            //
            // Defensive on a partial read: a well-formed kerbal manifest always
            // carries "seat" or "eva", so a parsed None means the re-read caught
            // a mid-write (the plugin's write is not guaranteed atomic). Keep the
            // last good value in that case — never clobber to null — so the
            // operator's label can't flicker blank and back.
            /* A camera network rename rewrites a command camera's names; an empty one is a read caught mid-write. */
            if cam.kind == CameraKind::Command
                && !manifest.camera_name.is_empty()
                && cam.set_names(manifest.camera_name, manifest.vessel_name)
            {
                info!(flight_id = id, camera = %cam.camera_name(), "camera renamed");
                relabeled.push(*id);
            }
            if cam.kind == CameraKind::Kerbal {
                if let Some(next) = crew_location_from_manifest(manifest.crew_location.as_deref()) {
                    if cam.set_crew_location(Some(next)) {
                        info!(
                            flight_id = id,
                            crew_location = ?next,
                            "kerbal crew_location changed — relabeling subscribers",
                        );
                        relabeled.push(*id);
                    }
                }
            }
        }
        // Mark relabeled cameras dirty (independent lock from the
        // cameras guard held here) so the consume loop pushes a fresh
        // camera-state-changed and browser tiles update seat<->EVA live.
        for id in &relabeled {
            self.mark_camera_dirty(*id).await;
        }

        // --- Step 2: attach new rings (skips destroyed cameras; they have
        // no ring file, so they won't appear in `found`).
        let mut attached: Vec<u32> = Vec::new();
        for (id, path) in &found {
            let found_identity = {
                let path = path.clone();
                tokio::task::spawn_blocking(move || ring_file_identity(&path))
                    .await
                    .ok()
                    .and_then(Result::ok)
                    .unwrap_or(0)
            };
            // A ring that reappears for a flight_id we already hold as a
            // destroyed tombstone means KSP reused that part.flightID for a
            // freshly spawned camera (it recycles ids across revert/recover),
            // so fall through and resurrect it: the insert below replaces the
            // tombstone with a fresh active entry and the attach is announced
            // to peers so their tiles rebind. A live entry with an unchanged
            // ring file identity is left untouched.
            //
            // A live (non-destroyed) entry whose ring identity *has* changed
            // means the plugin deleted and recreated the ring at this path
            // without a destroyed tombstone — e.g. RebuildCameraList tearing
            // down and rebuilding a camera on `onVesselChange` whose part
            // persisted across the switch. Without this check the old mmap
            // stays pointed at the unlinked file and the feed goes stale
            // forever, since nothing else in the registry ever changes to
            // signal a reattach is needed.
            let resurrecting = match cameras.get(id) {
                Some(existing) if existing.destroyed.load(Ordering::Acquire) => true,
                Some(existing) if existing.ring_identity != found_identity => {
                    info!(
                        flight_id = id,
                        "ring file identity changed with no destroyed tombstone — reattaching"
                    );
                    true
                }
                Some(_) => continue,
                None => false,
            };
            /* An in-place reattach is the same camera to its viewers, who are
            still connected and will not ask again, so what they asked of it
            carries over. Their departure clears it from the new entry as it
            would have from the old. A destroyed camera coming back is new. */
            let (display_sizes, forced_full_res, size_holds, manual_render_cap, shrink_delay) =
                match cameras.get(id) {
                    Some(old) if !old.destroyed.load(Ordering::Acquire) => (
                        old.display_sizes.lock().await.clone(),
                        old.forced_full_res.lock().await.clone(),
                        old.size_holds.lock().await.clone(),
                        *old.manual_render_cap.lock().await,
                        *old.shrink_delay.lock().unwrap_or_else(|e| e.into_inner()),
                    ),
                    _ => Default::default(),
                };
            match MmapFrameRing::open_self_describing(path) {
                Ok(ring) => {
                    // Each ring self-describes its geometry; a kerbal face ring
                    // (512²) is smaller than a full-tier part-camera ring, so we
                    // take the dims from the ring, not from any global default.
                    let ring_dims = ring.config();
                    let manifest = read_manifest(&self.shm_dir, *id).await;
                    attached.push(*id);
                    let attach = {
                        let mut counts =
                            self.attach_counts.lock().unwrap_or_else(|e| e.into_inner());
                        let n = counts.entry(*id).or_insert(0);
                        *n += 1;
                        *n
                    };
                    info!(
                        flight_id = id,
                        path = %path.display(),
                        max_dims = format!("{}x{}", ring_dims.max_width, ring_dims.max_height),
                        part_title = %manifest.part_title,
                        vessel = %manifest.vessel_name,
                        resurrected = resurrecting,
                        attach,
                        "camera ring attached",
                    );
                    cameras.insert(
                        *id,
                        Arc::new(CameraState {
                            flight_id: *id,
                            ring,
                            ring_identity: found_identity,
                            attach,
                            max_width: ring_dims.max_width,
                            max_height: ring_dims.max_height,
                            kind: camera_kind_from_manifest(&manifest.kind),
                            kerbal_persistent_id: manifest.kerbal_persistent_id,
                            command_centre: command_centre_from_manifest(&manifest),
                            crew_location: std::sync::Mutex::new(crew_location_from_manifest(
                                manifest.crew_location.as_deref(),
                            )),
                            frame_site: std::sync::Mutex::new(None),
                            frame_run: std::sync::Mutex::new(FrameRun::default()),
                            part_flight_id: manifest.part_flight_id,
                            part_name: manifest.part_name,
                            part_title: manifest.part_title,
                            names: std::sync::Mutex::new((
                                manifest.camera_name,
                                manifest.vessel_name,
                            )),
                            supports_zoom: manifest.supports_zoom,
                            fov_default: manifest.fov,
                            fov_min: manifest.fov_min,
                            fov_max: manifest.fov_max,
                            supports_pan: manifest.supports_pan,
                            pan_yaw_min: manifest.pan_yaw_min,
                            pan_yaw_max: manifest.pan_yaw_max,
                            pan_pitch_min: manifest.pan_pitch_min,
                            pan_pitch_max: manifest.pan_pitch_max,
                            destroyed: AtomicBool::new(false),
                            destruction_broadcast_sent: AtomicBool::new(false),
                            full: TierEncoder::new(Tier::Full),
                            reduced: TierEncoder::new(Tier::Reduced),
                            target_bitrate_bps: AtomicU32::new(0),
                            bandwidth_estimates: Mutex::new(std::collections::HashMap::new()),
                            effective_degrade: AtomicU32::new(0),
                            track_mode_bits: AtomicU32::new(0),
                            last_track_report_seq: AtomicU32::new(0),
                            last_sent: Mutex::new(None),
                            last_sequence: AtomicU64::new(0),
                            subscribers: AtomicUsize::new(0),
                            ramping: AtomicBool::new(false),
                            shrink_delay: std::sync::Mutex::new(shrink_delay),
                            display_sizes: Mutex::new(display_sizes),
                            manual_render_cap: Mutex::new(manual_render_cap),
                            forced_full_res: Mutex::new(forced_full_res),
                            size_holds: Mutex::new(size_holds),
                            capture_rate: RateWindow::new(),
                            sent_rate: RateWindow::new(),
                            send_tally: SendTally::default(),
                            keyframes_sent: AtomicU64::new(0),
                            keyframe_requests_received: AtomicU64::new(0),
                            control: Mutex::new(ControlState::default()),
                            control_block: std::sync::Mutex::new(None),
                            feed_watch: std::sync::Mutex::new(FeedWatch::default()),
                        }),
                    );
                }
                Err(e) => {
                    warn!(flight_id = id, path = %path.display(), error = %e, "failed to open ring");
                }
            }
        }

        // --- Step 3: drop cameras that have disappeared under normal
        // teardown (ring file gone AND not a pending destroyed camera).
        let mut removed = Vec::new();
        cameras.retain(|id, cam| {
            if cam.destroyed.load(Ordering::Acquire) {
                return true;
            }
            let still = found.contains_key(id);
            if !still {
                removed.push(*id);
            }
            still
        });
        for id in &removed {
            info!(flight_id = id, "camera ring removed (normal teardown)");
        }

        /* Destroyed cameras stay listed so the UI can show SIGNAL LOST until the
        craft changes: a normal-teardown removal (a vessel switch or relaunch
        tears its rings down) or global.inflight going false, which the consume
        loop handles through prune_tombstones. An attach alone (staging,
        docking, a crew or EVA rescan) is not a craft change and keeps them.
        Without the prune every relaunch left its tombstones in /cameras for
        the rest of the session. */
        if !removed.is_empty() {
            removed.extend(prune_acknowledged_tombstones(&mut cameras));
        }
        removed.sort_unstable();

        RescanOutcome {
            newly_destroyed,
            attached,
            removed,
        }
    }

    /// Mark the destruction broadcast as sent and delete the info.json
    /// tombstone. Called by the consume loop after broadcasting
    /// `camera-state-changed` for a destroyed camera.
    ///
    /// Deleting the file is our acknowledgment to the plugin that we've
    /// seen the tombstone; the protocol requires this because the plugin
    /// may exit immediately after writing it.
    pub async fn acknowledge_destruction(&self, flight_id: u32) {
        if let Some(cam) = self.cameras.read().await.get(&flight_id) {
            cam.destruction_broadcast_sent
                .store(true, Ordering::Release);
        }
        let path = self.shm_dir.join(format!("{flight_id}.info.json"));
        match tokio::fs::remove_file(&path).await {
            Ok(()) => info!(flight_id, "info.json tombstone deleted"),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                // Already deleted (e.g. by a previous sidecar instance).
            }
            Err(e) => {
                warn!(flight_id, error = %e, "failed to delete info.json tombstone");
            }
        }
    }

    /// Drop every destroyed camera whose destruction peers have already been
    /// told about. Used on scene exit, where a departing craft whose cameras
    /// were all destroyed produces no ring churn to trigger the rescan prune.
    pub async fn prune_tombstones(&self) -> Vec<u32> {
        let mut pruned = prune_acknowledged_tombstones(&mut *self.cameras.write().await);
        pruned.sort_unstable();
        pruned
    }

    pub async fn list(&self) -> Vec<CameraInfo> {
        let cams = self.snapshot().await;
        let primary_fps = self.primary_capture_fps().await;
        #[allow(clippy::type_complexity)]
        let (centres, live_fovs, live_limits, part_ends): (
            HashMap<u32, CommandTargetsStatus>,
            HashMap<u32, f32>,
            HashMap<u32, (Option<f32>, Option<f32>)>,
            HashMap<u32, (Option<f64>, Option<bool>)>,
        ) = self
            .last_status
            .lock()
            .await
            .as_ref()
            .map(|st| {
                let centres = st
                    .cameras
                    .iter()
                    .filter_map(|c| c.command_targets.clone().map(|cc| (c.flight_id, cc)))
                    .collect();
                let fovs = st.cameras.iter().map(|c| (c.flight_id, c.fov)).collect();
                let limits = st
                    .cameras
                    .iter()
                    .map(|c| (c.flight_id, (c.fov_min, c.fov_max)))
                    .collect();
                let ends = st
                    .cameras
                    .iter()
                    .map(|c| (c.flight_id, (c.part_end_ut, c.part_destroyed)))
                    .collect();
                (centres, fovs, limits, ends)
            })
            .unwrap_or_default();
        let mut out = Vec::with_capacity(cams.len());
        for s in &cams {
            let ctrl = s.control.lock().await.clone();
            let stats = s.stats(&ctrl, primary_fps).await;
            let (lmin, lmax) = live_limits.get(&s.flight_id).copied().unwrap_or_default();
            let (fov_min, fov_max) = live_fov_limits(lmin, lmax, s);
            let (part_end_ut, part_destroyed) =
                part_ends.get(&s.flight_id).copied().unwrap_or_default();
            out.push(CameraInfo {
                flight_id: s.flight_id,
                lifecycle: if s.destroyed.load(Ordering::Acquire) {
                    CameraLifecycle::Destroyed
                } else {
                    CameraLifecycle::Active
                },
                kind: s.kind,
                kerbal_persistent_id: s.kerbal_persistent_id,
                command_centre: command_centre_with(&s.command_centre, centres.get(&s.flight_id)),
                crew_location: s.crew_location(),
                track_mode: s.track_mode(),
                max_width: s.max_width,
                max_height: s.max_height,
                part_flight_id: s.part_flight_id,
                part_end_ut,
                part_destroyed,
                part_name: s.part_name.clone(),
                part_title: s.part_title.clone(),
                camera_name: s.camera_name(),
                vessel_name: s.vessel_name(),
                supports_zoom: s.supports_zoom,
                fov: effective_fov(live_fovs.get(&s.flight_id).copied(), s.fov_default),
                fov_min,
                fov_max,
                supports_pan: s.supports_pan,
                pan_yaw_min: s.pan_yaw_min,
                pan_yaw_max: s.pan_yaw_max,
                pan_pitch_min: s.pan_pitch_min,
                pan_pitch_max: s.pan_pitch_max,
                encoder_bitrate_bps: s.full.encoder_bitrate.load(Ordering::Acquire),
                target_bitrate_bps: s.target_bitrate_bps.load(Ordering::Acquire),
                degrade_level: s.current_degrade(),
                target_capture_fps: stats.target_capture_fps,
                displayed: stats.displayed,
                capture_fps: stats.capture_fps,
                sent_fps: stats.sent_fps,
                keyframes_sent: stats.keyframes_sent,
                keyframe_requests_received: stats.keyframe_requests_received,
                display_size: stats.display_size,
            });
        }
        // Stable ordering for tests + UX (a refresh shouldn't shuffle).
        out.sort_by_key(|c| c.flight_id);
        out
    }

    /// Primary capture rate the plugin reports pacing displayed cameras to.
    pub async fn primary_capture_fps(&self) -> f32 {
        self.last_status
            .lock()
            .await
            .as_ref()
            .and_then(|s| s.max_capture_fps)
            .filter(|f| *f > 0.0)
            .unwrap_or(DEFAULT_PRIMARY_CAPTURE_FPS)
    }

    pub async fn get(&self, flight_id: u32) -> Option<Arc<CameraState>> {
        self.cameras.read().await.get(&flight_id).cloned()
    }

    /// Read `global.status.json` and diff against the cached snapshot.
    /// Returns the set of changes that need broadcasting over the data
    /// channel — per-camera state deltas + adaptive-shed level changes.
    /// Tolerant of the file being absent (plugin hasn't written yet) or
    /// malformed (partial write — atomic rename normally prevents this,
    /// but better to skip a tick than crash).
    pub async fn poll_status(&self) -> StatusDelta {
        let path = self.shm_dir.join("global.status.json");
        let bytes = match tokio::fs::read(&path).await {
            Ok(b) => b,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return StatusDelta::default(),
            Err(e) => {
                warn!(path = %path.display(), error = %e, "status read failed");
                return StatusDelta::default();
            }
        };
        let mut parsed: GlobalStatusFile = match serde_json::from_slice(&bytes) {
            Ok(s) => s,
            Err(e) => {
                warn!(error = %e, "status parse failed");
                return StatusDelta::default();
            }
        };

        let mut delta = StatusDelta::default();
        let cameras = self.cameras.read().await;
        let mut last = self.last_status.lock().await;

        // Shed-level changes are global — emit one adaptive-shed
        // message whenever the level moves.
        if last
            .as_ref()
            .map(|s| s.shed_level != parsed.shed_level)
            .unwrap_or(true)
        {
            delta.adaptive_shed = Some((parsed.shed_level, parsed.ksp_fps));
        }

        /* Background capture ceiling moves when the plugin sheds or restores the
        background rung, and every background_capturing camera's requested rate is derived
        from it — so a move has to be pushed back down to the control blocks.
        Reported rather than flushed here because `cameras` is read-locked;
        the consume loop reflushes once the borrow ends. */
        if last
            .as_ref()
            .map(|s| s.background_capture_fps != parsed.background_capture_fps)
            .unwrap_or(parsed.background_capture_fps > 0.0)
        {
            delta.background_ceiling_changed = true;
        }

        /*
         * Global settings are broadcast as one SettingsState whenever any of
         * them moves (or on first poll, when `last` is None). The mission-time
         * capture_ut advances on every ~1Hz plugin write, so in a live scene
         * this is the intended ~1Hz clock heartbeat; when KSP is paused UT
         * holds steady and nothing is emitted.
         */
        let settings_changed = last
            .as_ref()
            .map(|s| {
                s.throttle_main_screen != parsed.throttle_main_screen
                    || s.capture_ut != parsed.capture_ut
                    || s.capture_epoch != parsed.capture_epoch
                    || s.time_warp_rate != parsed.time_warp_rate
                    || s.lens_levels != parsed.lens_levels
            })
            .unwrap_or(true);
        if settings_changed {
            delta.settings = Some(settings_from_status(&parsed));
        }

        // kOS track-mode proposals echoed up the status channel: adopt a
        // camera's reported track_mode when its track_report_seq advances
        // (exactly once per kOS SetTrackMode). Collected here, applied after the
        // guards drop — adopt re-locks the cameras map, so it can't run while
        // this read guard is held. Independent of the render-state diff below (a
        // kOS set need not move render state).
        let mut adopts: Vec<(u32, TrackMode)> = Vec::new();

        /* A targets list keeps the UT it first had while its content holds,
        so the stored snapshot and every delta name the same UT. */
        if let Some(prev) = last.as_ref() {
            for cam in parsed.cameras.iter_mut() {
                let Some(p) = prev.cameras.iter().find(|c| c.flight_id == cam.flight_id) else {
                    continue;
                };
                if command_targets_changed(&p.command_targets, &cam.command_targets) {
                    continue;
                }
                if let (Some(now), Some(before)) =
                    (cam.command_targets.as_mut(), p.command_targets.as_ref())
                {
                    now.ut = before.ut;
                }
            }
        }

        // Per-camera diffs. Only flag cameras whose effective state moved.
        let mut unsent_zoom = Vec::new();
        for (index, cam_status) in parsed.cameras.iter().enumerate() {
            if let Some(cam) = cameras.get(&cam_status.flight_id) {
                let reported_seq = cam_status.track_report_seq;
                if reported_seq != 0
                    && reported_seq != cam.last_track_report_seq.load(Ordering::Acquire)
                {
                    // Consume this report exactly once (a level-triggered echo
                    // keeps reporting the same seq until the next kOS set).
                    cam.last_track_report_seq
                        .store(reported_seq, Ordering::Release);
                    adopts.push((
                        cam_status.flight_id,
                        track_mode_from_u32(cam_status.track_mode),
                    ));
                }
            }
            let prev = last.as_ref().and_then(|s| {
                s.cameras
                    .iter()
                    .find(|c| c.flight_id == cam_status.flight_id)
            });
            let changed = match prev {
                None => true,
                Some(p) => {
                    p.render_width != cam_status.render_width
                        || p.render_height != cam_status.render_height
                        || p.operator_width != cam_status.operator_width
                        || p.operator_height != cam_status.operator_height
                        || p.layers != cam_status.layers
                        || p.operator_layers != cam_status.operator_layers
                        || fov_moved(p.fov, cam_status.fov)
                        || fov_limit_moved(p.fov_min, cam_status.fov_min)
                        || fov_limit_moved(p.fov_max, cam_status.fov_max)
                        || (p.pan_yaw - cam_status.pan_yaw).abs() > 0.01
                        || (p.pan_pitch - cam_status.pan_pitch).abs() > 0.01
                        || command_track_changed(&p.command_track, &cam_status.command_track)
                        || command_targets_changed(&p.command_targets, &cam_status.command_targets)
                        || p.part_end_ut != cam_status.part_end_ut
                        || p.part_destroyed != cam_status.part_destroyed
                }
            };
            if !changed {
                if let Some(p) = prev {
                    unsent_zoom.push((index, p.fov, p.fov_min, p.fov_max));
                }
                continue;
            }
            let Some(cam) = cameras.get(&cam_status.flight_id) else {
                continue;
            };
            let (viewer_quality, background_capturing, stats) = {
                /* What the plugin was told, so a forced camera reports no preset. */
                let ctrl = cam
                    .control_for_plugin(&cam.control.lock().await.clone())
                    .await;
                let primary_fps = parsed
                    .max_capture_fps
                    .filter(|f| *f > 0.0)
                    .unwrap_or(DEFAULT_PRIMARY_CAPTURE_FPS);
                (
                    ctrl.viewer_level.and_then(QualityPreset::from_viewer_level),
                    // "Humming" is simply "we asked this camera for a reduced
                    // rate" — the same fact the plugin was told, so the state we
                    // publish can't drift from the state we commanded.
                    ctrl.capture_fps.is_some(),
                    cam.stats(&ctrl, primary_fps).await,
                )
            };
            delta.changed_cameras.push(ProtocolCameraState {
                flight_id: cam_status.flight_id,
                attach: cam.attach,
                lifecycle: if cam.destroyed.load(Ordering::Acquire) {
                    CameraLifecycle::Destroyed
                } else {
                    CameraLifecycle::Active
                },
                kind: cam.kind,
                kerbal_persistent_id: cam.kerbal_persistent_id,
                command_centre: command_centre_with(
                    &cam.command_centre,
                    cam_status.command_targets.as_ref(),
                ),
                command_track: cam_status.command_track.clone(),
                capture_state: cam.capture_state_with(background_capturing),
                crew_location: cam.crew_location(),
                track_mode: cam.track_mode(),
                part_flight_id: cam.part_flight_id,
                part_end_ut: cam_status.part_end_ut,
                part_destroyed: cam_status.part_destroyed,
                part_name: cam.part_name.clone(),
                part_title: cam.part_title.clone(),
                camera_name: cam.camera_name(),
                vessel_name: cam.vessel_name(),
                layers: cam_status.layers.clone(),
                operator_layers: cam_status.operator_layers.clone(),
                render_width: cam_status.render_width,
                render_height: cam_status.render_height,
                operator_width: cam_status.operator_width,
                operator_height: cam_status.operator_height,
                max_width: Some(cam.max_width),
                max_height: Some(cam.max_height),
                supports_zoom: cam.supports_zoom,
                fov: cam_status.fov,
                fov_min: live_fov_limits(cam_status.fov_min, cam_status.fov_max, cam).0,
                fov_max: live_fov_limits(cam_status.fov_min, cam_status.fov_max, cam).1,
                supports_pan: cam.supports_pan,
                pan_yaw: cam_status.pan_yaw,
                pan_pitch: cam_status.pan_pitch,
                pan_yaw_min: cam.pan_yaw_min,
                pan_yaw_max: cam.pan_yaw_max,
                pan_pitch_min: cam.pan_pitch_min,
                pan_pitch_max: cam.pan_pitch_max,
                encoder_bitrate_bps: cam.full.encoder_bitrate.load(Ordering::Acquire),
                target_bitrate_bps: cam.target_bitrate_bps.load(Ordering::Acquire),
                degrade_level: cam.current_degrade(),
                viewer_quality,
                quality_limited_by: quality_limited_reason(
                    cam_status.operator_width,
                    cam_status.render_width,
                    viewer_quality,
                ),
                target_capture_fps: stats.target_capture_fps,
                displayed: stats.displayed,
                capture_fps: stats.capture_fps,
                sent_fps: stats.sent_fps,
                keyframes_sent: stats.keyframes_sent,
                keyframe_requests_received: stats.keyframe_requests_received,
                display_size: stats.display_size,
            });
        }

        let raw_export = GlobalStatusFileExport::from(&parsed);

        /* The next diff has to measure from what clients were last told, or a
         * slow drift stays under the thresholds on every poll and never sends. */
        for (index, fov, fov_min, fov_max) in unsent_zoom {
            let held = &mut parsed.cameras[index];
            held.fov = fov;
            held.fov_min = fov_min;
            held.fov_max = fov_max;
        }

        /* Push the snapshot to the run-log ring iff it's actually new (the
         * consume loop polls way faster than the plugin writes). Compared with
         * the held values applied, or a camera resting under the threshold
         * would differ on every poll; the entry keeps the raw export. Capped
         * at STATUS_LOG_CAP entries; oldest evicted when full. */
        if last.as_ref() != Some(&parsed) {
            let entry = StatusLogEntry {
                t_ms: self.epoch.elapsed().as_millis() as u64,
                status: raw_export,
            };
            // VecDeque: pop_front is O(1); a Vec::remove(0) here would
            // shift 12k entries on every append once the cap is hit.
            let mut log = self.status_log.lock().await;
            if log.len() >= STATUS_LOG_CAP {
                log.pop_front();
            }
            log.push_back(entry);
        }

        *last = Some(parsed);

        // Drop the poll locks before adopting: adopt_track_report re-locks the
        // cameras map + the camera's control mutex, which must not nest under
        // the read guard held above.
        drop(last);
        drop(cameras);
        for (flight_id, mode) in adopts {
            self.adopt_track_report(flight_id, mode).await;
        }
        delta
    }

    /// Flush a camera's in-memory `ControlState` into its shared-memory
    /// control block (`<flight_id>.control.bin`), published under a seqlock
    /// the plugin reads each frame. Replaces the old JSON-file-and-rename
    /// path; the block is collision-proof (a monotonic seq, not mtime) so a
    /// rapid rate=0 stop right after a drag can't be missed. The block is
    /// created on first flush and persists for the camera's life so the
    /// seqlock counter keeps advancing. No-op if the camera is gone.
    ///
    /// Always the state as it stands, read and written under the state's lock.
    /// Writers race (a viewer's message, the reaper, the consume loop), and one
    /// that wrote a state it read earlier could overwrite a newer one, leaving
    /// the plugin asleep while this side believes the camera awake.
    pub async fn flush_control(&self, flight_id: u32) -> std::io::Result<()> {
        let Some(cam) = self.get(flight_id).await else {
            return Ok(());
        };
        let current = cam.control.lock().await;
        let state = cam.control_for_plugin(&current).await;
        let mut guard = cam.control_block.lock().unwrap_or_else(|e| e.into_inner());
        if guard.is_none() {
            let path = self.shm_dir.join(format!("{flight_id}.control.bin"));
            *guard = Some(ControlBlock::create(&path)?);
        }
        guard
            .as_mut()
            .expect("just created if absent")
            .write(&state);
        Ok(())
    }

    /*
     * Write global.control.json with the requested throttle state and a
     * monotonic seq. The seq is seeded on first write from the on-disk file
     * so a restarted sidecar doesn't re-issue a seq the plugin has already
     * seen; subsequent calls bump atomically. The plugin acts only when seq
     * increases, so concurrent peer handlers composing cleanly is safe.
     */
    pub async fn write_global_control(&self, throttle_main_screen: bool) -> std::io::Result<()> {
        let path = self.shm_dir.join("global.control.json");

        /* Seed from on-disk seq on first write (compare-and-swap 0 -> seed). */
        if self.global_control_seq.load(Ordering::Acquire) == 0 {
            let seed = match tokio::fs::read(&path).await {
                Ok(b) => serde_json::from_slice::<GlobalControlFile>(&b)
                    .map(|f| f.seq)
                    .unwrap_or(0),
                Err(_) => 0,
            };
            /* Only write if still 0; another concurrent call may have won. */
            let _ = self.global_control_seq.compare_exchange(
                0,
                seed,
                Ordering::AcqRel,
                Ordering::Acquire,
            );
        }

        let seq = self.global_control_seq.fetch_add(1, Ordering::AcqRel) + 1;
        let payload = GlobalControlFile {
            throttle_main_screen,
            seq,
        };
        let json = serde_json::to_string(&payload)
            .map_err(|e| std::io::Error::new(std::io::ErrorKind::InvalidData, e))?;
        let tmp = path.with_extension("json.tmp");
        tokio::fs::write(&tmp, json.as_bytes()).await?;
        tokio::fs::rename(&tmp, &path).await?;
        Ok(())
    }

    /// Append a request to `global.commands.json` under the next id and
    /// return the id. The plugin applies each id once.
    async fn append_command(&self, op: CommandOp) -> std::io::Result<u64> {
        let mut queue = self.command_queue.lock().await;
        self.seed_commands(&mut queue).await;
        let id = queue.push(op);
        self.write_commands(&queue).await?;
        Ok(id)
    }

    async fn seed_commands(&self, queue: &mut CommandQueue) {
        if !queue.is_seeded() {
            let on_disk = tokio::fs::read(self.shm_dir.join(COMMANDS_FILE)).await.ok();
            queue.seed(on_disk.as_deref());
        }
    }

    async fn write_commands(&self, queue: &CommandQueue) -> std::io::Result<()> {
        let path = self.shm_dir.join(COMMANDS_FILE);
        let json = queue
            .to_json()
            .map_err(|e| std::io::Error::new(std::io::ErrorKind::InvalidData, e))?;
        /* Opened before the file is first written, so the plugin, which
         * looks for the signal when it sees the file change, finds it
         * complete. */
        self.open_command_signal();
        let tmp = path.with_extension("json.tmp");
        tokio::fs::write(&tmp, json.as_bytes()).await?;
        tokio::fs::rename(&tmp, &path).await?;
        if let Some(s) = self
            .command_signal
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .as_ref()
        {
            s.bump();
        }
        Ok(())
    }

    fn open_command_signal(&self) {
        let mut signal = self
            .command_signal
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        if signal.is_some() {
            return;
        }
        match ChangeSignal::open(&self.shm_dir.join(COMMANDS_SIGNAL_FILE)) {
            Ok(s) => {
                *signal = Some(s);
                self.command_signal_warned.store(false, Ordering::Relaxed);
            }
            Err(e) => {
                if !self.command_signal_warned.swap(true, Ordering::Relaxed) {
                    warn!(error = %e, "command signal open failed; the plugin falls back to its timed read");
                }
            }
        }
    }

    /*
     * Write the anchor table into the commands file. The table lock is held
     * across the write so two changes can never land out of order.
     */
    async fn publish_anchors(&self, table: &AnchorTable) -> std::io::Result<()> {
        let mut queue = self.command_queue.lock().await;
        self.seed_commands(&mut queue).await;
        queue.set_anchors(table.to_sets(self.anchor_boot));
        self.write_commands(&queue).await
    }

    /// Start this process with no anchors in the commands file: whatever is
    /// there belongs to the clients of a sidecar that has gone.
    pub async fn reset_anchors(&self) {
        let table = self.anchors.lock().await;
        if let Err(e) = self.publish_anchors(&table).await {
            warn!(error = %e, "anchor reset write failed");
        }
    }

    /// Replace (or clear, with `anchors` absent) a client's anchors on one
    /// camera. Errors on an unknown camera, a malformed set or a failed write.
    pub async fn set_anchors(
        &self,
        peer_id: u32,
        payload: crate::protocol::SetAnchorsPayload,
    ) -> Result<(), String> {
        let flight_id = payload.flight_id;
        if let Some(anchors) = &payload.anchors {
            if self.get(flight_id).await.is_none() {
                return Err(format!("no camera with flight_id={flight_id}"));
            }
            validate_anchor_set(anchors)?;
        }
        let mut table = self.anchors.lock().await;
        if !table.set(peer_id, flight_id, payload.anchors) {
            return Ok(());
        }
        self.publish_anchors(&table)
            .await
            .map_err(|e| format!("anchor write failed: {e}"))
    }

    /// Forget a client's anchors on every camera. Peer-scoped for the same
    /// reason as `forget_display_size_all`: a client can set anchors on a
    /// camera it never bound a slot to. Called on graceful Disconnect and in
    /// the dead-peer reaper.
    pub async fn forget_anchors_all(&self, peer_id: u32) {
        let mut table = self.anchors.lock().await;
        if table.forget_peer(peer_id) {
            if let Err(e) = self.publish_anchors(&table).await {
                warn!(peer_id, error = %e, "anchor forget write failed");
            }
        }
    }

    /// Queue a command camera for the plugin to create. Errors on a malformed
    /// request or a failed write; whether the vantage exists is the game's
    /// call, and a refused one simply never appears.
    pub async fn request_create_command_camera(
        &self,
        payload: CreateCommandCameraPayload,
    ) -> Result<u64, String> {
        validate_create(&payload)?;
        self.append_command(CommandOp::Create(payload))
            .await
            .map_err(|e| format!("command request write failed: {e}"))
    }

    /// Queue a saved camera network for the plugin to create or replace.
    /// Errors with a `NetworkResult` code on a malformed request or a failed
    /// write; everything else is answered by the plugin.
    pub async fn request_save_network(
        &self,
        payload: SaveNetworkPayload,
    ) -> Result<u64, crate::commands::NetworkRefusal> {
        validate_save_network(&payload)?;
        self.append_command(CommandOp::SaveNetwork(payload))
            .await
            .map_err(|e| ("writeFailed", format!("command request write failed: {e}")))
    }

    /// Queue a saved camera network's deletion, as `request_save_network`.
    pub async fn request_delete_network(
        &self,
        payload: DeleteNetworkPayload,
    ) -> Result<u64, crate::commands::NetworkRefusal> {
        validate_delete_network(&payload)?;
        self.append_command(CommandOp::DeleteNetwork(payload))
            .await
            .map_err(|e| ("writeFailed", format!("command request write failed: {e}")))
    }

    /// Queue the destruction of a created command camera. Errors on an
    /// unknown camera, one that is not a command camera, or the settings
    /// camera.
    pub async fn request_destroy_command_camera(&self, flight_id: u32) -> Result<u64, String> {
        let Some(cam) = self.get(flight_id).await else {
            return Err(format!("no camera with flight_id={flight_id}"));
        };
        if cam.kind != CameraKind::Command {
            return Err(format!("camera {flight_id} is not a command camera"));
        }
        if !cam.command_centre.as_ref().is_some_and(|c| c.created) {
            return Err(format!(
                "camera {flight_id} is the game's own command camera and can not be destroyed"
            ));
        }
        self.append_command(CommandOp::Destroy(DestroyCommandCameraPayload {
            flight_id,
        }))
        .await
        .map_err(|e| format!("command request write failed: {e}"))
    }

    /// Queue an aim change for a command camera. Errors on an unknown or
    /// non-command camera, a malformed aim, while the plugin reports a
    /// command authority holding the lock (with `ErrorCode::CommandLocked`),
    /// or when the aim's craft is missing from the camera's latest target
    /// list (with `ErrorCode::CommandTargetUnknown`).
    pub async fn request_command_aim(
        &self,
        payload: SetCommandAimPayload,
    ) -> Result<u64, (String, Option<ErrorCode>)> {
        let flight_id = payload.flight_id;
        let Some(cam) = self.get(flight_id).await else {
            return Err((format!("no camera with flight_id={flight_id}"), None));
        };
        if cam.kind != CameraKind::Command {
            return Err((format!("camera {flight_id} is not a command camera"), None));
        }
        if let Some(a) = &payload.aim {
            validate_aim(a).map_err(|e| (e, None))?;
        }
        if let Some(owner) = self.command_lock_owner(flight_id).await {
            return Err((
                format!("{owner} holds the command camera lock; aim refused"),
                Some(ErrorCode::CommandLocked),
            ));
        }
        if let Some(pid) = payload.aim.as_ref().and_then(aim_craft) {
            if self.command_target_unknown(flight_id, pid).await {
                return Err((
                    format!("craft {pid} is not among camera {flight_id}'s targets; aim refused"),
                    Some(ErrorCode::CommandTargetUnknown),
                ));
            }
        }
        self.append_command(CommandOp::Aim(payload))
            .await
            .map_err(|e| (format!("command request write failed: {e}"), None))
    }

    /*
     * Whether the plugin's last target list for this camera lacks `pid`. With
     * no list yet, or an empty one (the plugin writes that when listing
     * fails), the plugin decides.
     */
    async fn command_target_unknown(&self, flight_id: u32, pid: u32) -> bool {
        let status = self.last_status.lock().await;
        let Some(listed) = status
            .as_ref()
            .and_then(|s| s.cameras.iter().find(|c| c.flight_id == flight_id))
            .and_then(|c| c.command_targets.as_ref())
        else {
            return false;
        };
        !listed.targets.is_empty() && !listed.targets.iter().any(|t| t.persistent_id == pid)
    }

    /// The command authority the plugin last reported for this camera, if any.
    async fn command_lock_owner(&self, flight_id: u32) -> Option<String> {
        let status = self.last_status.lock().await;
        status
            .as_ref()?
            .cameras
            .iter()
            .find(|c| c.flight_id == flight_id)?
            .command_track
            .as_ref()?
            .authority
            .as_ref()
            .map(|a| a.owner.clone())
    }

    /// Update the `subscribed` flag in the cam's ControlState and flush
    /// the whole struct to `<flight_id>.control.json`. Called from the
    /// peer subscribe path (true on add_track) and the consume loop's
    /// dead-track pruner (false on last-release). The plugin polls
    /// control.json by mtime, so the next tick after this flush is
    /// when the camera wakes / sleeps.
    /// Returns whether the flag changed.
    pub async fn set_subscribed(&self, flight_id: u32, subscribed: bool) -> bool {
        let Some(cam) = self.get(flight_id).await else {
            return false;
        };
        {
            let mut ctrl = cam.control.lock().await;
            if ctrl.subscribed == subscribed {
                return false; // no transition, no flush
            }
            ctrl.subscribed = subscribed;
        }
        if let Err(e) = self.flush_control(flight_id).await {
            warn!(flight_id, error = %e, "set_subscribed flush failed");
        }
        true
    }

    /**
     * Looks for cameras with viewers whose ring has stopped moving, and does what
     * can be done without disturbing their viewers: publishes the control block
     * again, so a plugin that missed a write or lost the file reads it afresh,
     * and asks for a keyframe. The log line is the point when this does not
     * help, since it separates a camera the plugin stopped capturing from a
     * viewer that stopped showing a feed still arriving.
     */
    pub async fn recover_silent_feeds(&self, now: Instant) {
        let primary_fps = self.primary_capture_fps().await;
        let cameras = self.snapshot().await;
        for cam in &cameras {
            if cam.destroyed.load(Ordering::Acquire) {
                continue;
            }
            let viewers = cam.subscribers.load(Ordering::Acquire);
            let sequence = cam.ring.published_sequence();
            let (subscribed, target_fps) = {
                let ctrl = cam.control.lock().await;
                (ctrl.subscribed, cam.target_capture_fps(&ctrl, primary_fps))
            };
            let verdict = cam
                .feed_watch
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .observe(now, viewers > 0, sequence, target_fps);
            match verdict {
                FeedVerdict::Quiet => {}
                FeedVerdict::Resumed {
                    silent_for,
                    attempts,
                } => info!(
                    flight_id = cam.flight_id,
                    silent_s = silent_for.as_secs(),
                    attempts,
                    "camera is capturing again"
                ),
                FeedVerdict::Silent {
                    silent_for,
                    attempt,
                } => {
                    let others_capturing = cameras
                        .iter()
                        .filter(|c| {
                            c.flight_id != cam.flight_id && c.capture_rate.rate_at(now) > 0.0
                        })
                        .count();
                    warn!(
                        flight_id = cam.flight_id,
                        camera = %cam.camera_name(),
                        viewers,
                        subscribed,
                        target_fps,
                        ring_sequence = sequence,
                        silent_s = silent_for.as_secs(),
                        attempt,
                        others_capturing,
                        "camera with viewers has captured nothing; publishing its control block again"
                    );
                    self.forget_lost_control_block(cam).await;
                    if let Err(e) = self.flush_control(cam.flight_id).await {
                        warn!(flight_id = cam.flight_id, error = %e, "silent feed flush failed");
                    }
                    cam.request_keyframe();
                }
            }
        }
    }

    /// Drops a control block whose file has gone, so the next flush makes a new
    /// one the plugin can open. A block still on disk is kept, since creating
    /// one truncates it and restarts its sequence.
    async fn forget_lost_control_block(&self, cam: &CameraState) {
        let path = self.shm_dir.join(format!("{}.control.bin", cam.flight_id));
        if tokio::fs::metadata(&path).await.is_err() {
            *cam.control_block.lock().unwrap_or_else(|e| e.into_inner()) = None;
        }
    }

    /// Zero a camera's persistent pan/zoom rates (the disconnect deadman).
    /// Called from the dead-peer cleanup so a browser that dropped mid-hold
    /// doesn't leave the camera drifting to its travel limit. Writes
    /// `Some(0.0)` (an explicit stop) rather than `None` (which the plugin
    /// reads as "unchanged" and would leave the last non-zero rate running).
    /// Leaves the absolute `pan_yaw`/`fov` untouched so the camera holds its
    /// last framed position. No-op + no flush if all three are already
    /// stopped (`Some(0.0)` or `None`).
    pub async fn zero_rates(&self, flight_id: u32) {
        let Some(cam) = self.get(flight_id).await else {
            return;
        };
        {
            let mut ctrl = cam.control.lock().await;
            let already_stopped = |r: Option<f32>| r.unwrap_or(0.0) == 0.0;
            if already_stopped(ctrl.pan_yaw_rate)
                && already_stopped(ctrl.pan_pitch_rate)
                && already_stopped(ctrl.zoom_rate)
            {
                return; // nothing to stop, no flush
            }
            ctrl.pan_yaw_rate = Some(0.0);
            ctrl.pan_pitch_rate = Some(0.0);
            ctrl.zoom_rate = Some(0.0);
        }
        if let Err(e) = self.flush_control(flight_id).await {
            warn!(flight_id, error = %e, "zero_rates flush failed");
        }
    }

    /// Snapshot of all camera Arcs — used by the consume loop to iterate
    /// without holding the registry's RwLock while encoding.
    pub async fn snapshot(&self) -> Vec<Arc<CameraState>> {
        self.cameras.read().await.values().cloned().collect()
    }

    /// Apply a viewer's quality request: store the preset (last write
    /// wins across peers; there is one server-wide slot, not one per
    /// subscriber) and flush the mapped viewer level to the plugin's
    /// control block. `None` clears the clamp (auto). The plugin folds
    /// the level into the SAME resolution path the adaptive shed uses,
    /// as min(operator ceiling, shed scale, viewer scale); this method
    /// never touches the adaptive controller's state. Marks the camera
    /// dirty so the consume loop broadcasts the new authoritative state
    /// to every peer. Errors only on an unknown camera.
    pub async fn apply_viewer_quality(
        &self,
        flight_id: u32,
        preset: Option<QualityPreset>,
    ) -> Result<(), String> {
        let Some(cam) = self.get(flight_id).await else {
            return Err(format!("no camera with flight_id={flight_id}"));
        };
        {
            let mut ctrl = cam.control.lock().await;
            ctrl.viewer_level = preset.map(|p| p.viewer_level());
        }
        if let Err(e) = self.flush_control(flight_id).await {
            warn!(flight_id, error = %e, "viewer quality flush failed");
            return Err(format!("control flush failed: {e}"));
        }
        self.mark_camera_dirty(flight_id).await;
        Ok(())
    }

    /// Apply a browser auto-track request: store the mode (server-authoritative,
    /// last write wins across peers), mirror it to the publish atomic, flush it
    /// to the plugin's control block, and mark the camera dirty so every browser
    /// reflects the new tracking state. The plugin only acts on it for a pan+zoom
    /// camera; `None` stops tracking. A browser track overrides a kOS aim on the
    /// same camera. Errors only on an unknown camera.
    pub async fn apply_track_target(&self, flight_id: u32, mode: TrackMode) -> Result<(), String> {
        if self.get(flight_id).await.is_none() {
            return Err(format!("no camera with flight_id={flight_id}"));
        }
        self.set_track_mode_authoritative(flight_id, mode).await
    }

    /// The single authoritative track_mode write, serialized per camera by the
    /// `cam.control` lock. Sets `ControlState.track_mode`, bumps `track_seq`
    /// (so the plugin applies it on the edge and a later stale flush can't
    /// revert it), mirrors the lock-free publish atom, flushes to the control
    /// block, and marks the camera dirty (every browser reflects it). Called by
    /// BOTH a browser `SetTrackTarget` and the sidecar adopting a kOS report; a
    /// near-simultaneous pair is serialized here (last to take the lock wins the
    /// mode, both sides converge to it). Errors only on a flush failure.
    async fn set_track_mode_authoritative(
        &self,
        flight_id: u32,
        mode: TrackMode,
    ) -> Result<(), String> {
        let Some(cam) = self.get(flight_id).await else {
            return Ok(()); // camera gone this tick — nothing to write
        };
        {
            let mut ctrl = cam.control.lock().await;
            ctrl.track_mode = mode;
            ctrl.track_seq = ctrl.track_seq.wrapping_add(1);
        }
        // Mirror to the lock-free publish source BEFORE the broadcast so
        // list()/protocol_state read the new value.
        cam.set_track_mode_bits(mode);
        if let Err(e) = self.flush_control(flight_id).await {
            warn!(flight_id, error = %e, "track target flush failed");
            return Err(format!("control flush failed: {e}"));
        }
        self.mark_camera_dirty(flight_id).await;
        Ok(())
    }

    /// Adopt a kOS-originated track_mode PROPOSAL reported up the status channel.
    /// Called from `poll_status` when a camera's `track_report_seq` advances.
    /// Routes through the same authoritative write as a browser set, so the two
    /// converge to whichever the sidecar serializes last. The per-camera
    /// last-consumed report seq (checked in `poll_status`) makes this fire
    /// exactly once per kOS set — no re-adopt loop.
    pub async fn adopt_track_report(&self, flight_id: u32, mode: TrackMode) {
        if let Err(e) = self.set_track_mode_authoritative(flight_id, mode).await {
            warn!(flight_id, error = %e, "adopt kOS track report failed");
        }
    }

    /// Recompute a camera's effective render size (auto MAX-across-consumers ∩
    /// manual cap) and flush it into `ControlState.width/height` → the plugin.
    /// Background-capture CEILING last published by the plugin, in fps. 0 when the
    /// operator forbade it, when the plugin has shed it under load, or when
    /// talking to a plugin too old to report it.
    pub async fn background_ceiling_fps(&self) -> f32 {
        self.last_status
            .lock()
            .await
            .as_ref()
            .map(|s| s.background_capture_fps)
            .unwrap_or(0.0)
    }

    /// Record a consumer's background-capture request. A rate of 0 (or less)
    /// withdraws it. Returns whether the aggregate changed, so callers skip a
    /// redundant reflush.
    pub async fn set_background_request(&self, peer_id: u32, fps: f32) -> bool {
        let before = self.requested_background_fps().await;
        {
            let mut reqs = self.background_requests.lock().await;
            if fps > 0.0 && fps.is_finite() {
                reqs.insert(peer_id, fps);
            } else {
                reqs.remove(&peer_id);
            }
        }
        self.requested_background_fps().await != before
    }

    /// Drop a consumer's request on unsubscribe / disconnect / peer reap.
    /// Returns whether an entry was actually removed. Idempotent.
    ///
    /// Not optional: leaving an entry behind pins background capture on for the rest of
    /// the session with nobody watching, which is the v1.6.3 degrade leak
    /// reproduced exactly.
    pub async fn forget_background_request(&self, peer_id: u32) -> bool {
        self.background_requests
            .lock()
            .await
            .remove(&peer_id)
            .is_some()
    }

    /// Highest background rate any connected consumer is asking for. 0 when
    /// nobody asked — the stock case, which costs nothing.
    pub async fn requested_background_fps(&self) -> f32 {
        self.background_requests
            .lock()
            .await
            .values()
            .copied()
            .fold(0.0f32, f32::max)
    }

    /// Background rate actually in force: what consumers asked for, bounded by
    /// what the plugin permits. Both terms must be non-zero — a request with no
    /// operator headroom, or headroom nobody asked for, means no background capture.
    pub async fn effective_background_fps(&self) -> f32 {
        let requested = self.requested_background_fps().await;
        if requested <= 0.0 {
            return 0.0;
        }
        requested.min(self.background_ceiling_fps().await)
    }

    /// Push a recomputed capture rate to every camera. Needed whenever the
    /// AGGREGATE moves rather than one camera's demand: a consumer changing or
    /// withdrawing its background request, a consumer disconnecting, or the plugin
    /// shedding its ceiling. Reuses the render-size flush because that path
    /// already recomputes and writes the whole control block.
    pub async fn reflush_all_capture_rates(&self) {
        let ids: Vec<u32> = self.cameras.read().await.keys().copied().collect();
        for flight_id in ids {
            if let Err(e) = self.flush_effective_render_size(flight_id).await {
                tracing::warn!(flight_id, error = %e, "capture-rate reflush failed");
            }
        }
    }

    /// Called after any display-size report, forget, or manual-cap change. The
    /// plugin's adaptive-shed min() still rides underneath on the game side.
    /// A fall in demand waits out `SHRINK_HOLD` first.
    pub async fn flush_effective_render_size(&self, flight_id: u32) -> std::io::Result<()> {
        self.flush_render_size_at(flight_id, Instant::now(), false)
            .await
    }

    /// Applies every held shrink whose `SHRINK_HOLD` has run out. Called from
    /// the consume loop's tick, since nothing else may arrive to apply it.
    pub async fn settle_render_shrinks(&self, now: Instant) {
        let due: Vec<u32> = self
            .cameras
            .read()
            .await
            .iter()
            .filter(|(_, cam)| {
                cam.shrink_delay
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .due(now)
            })
            .map(|(id, _)| *id)
            .collect();
        for flight_id in due {
            if let Err(e) = self.flush_render_size_at(flight_id, now, false).await {
                warn!(flight_id, error = %e, "held shrink flush failed");
            }
        }
    }

    async fn flush_render_size_at(
        &self,
        flight_id: u32,
        now: Instant,
        immediate: bool,
    ) -> std::io::Result<()> {
        let Some(cam) = self.get(flight_id).await else {
            return Ok(()); // camera gone this tick — nothing to flush
        };
        let target = cam.effective_render_size().await;
        let eff = cam
            .shrink_delay
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .settle(target, now, immediate);
        /* Demand drives the capture RATE as well as the size: a subscribed
        camera nobody is displaying runs background capture instead of running at full rate.
        Recomputed here because this is exactly the path every display-size
        change already flows through. */
        let fps = cam
            .requested_capture_fps(self.effective_background_fps().await)
            .await;
        /* Promotion: this camera was in background capture and is now being displayed. Force
        an IDR, because background capture stream's periodic keyframe is counted in encoded
        frames (fps * 2), so at 1fps the next natural one can be ~60 seconds
        away — the feed would stay unrenderable long past the point the
        operator expects it. */
        {
            let was_background = cam.control.lock().await.capture_fps.is_some();
            if was_background && fps.is_none() {
                cam.begin_ramp();
            }
        }
        {
            let mut ctrl = cam.control.lock().await;
            let (w, h) = match eff {
                Some((w, h)) => (Some(w), Some(h)),
                None => (None, None),
            };
            ctrl.width = w;
            ctrl.height = h;
            ctrl.capture_fps = fps;
        }
        self.flush_control(flight_id).await?;
        self.mark_camera_dirty(flight_id).await;
        Ok(())
    }

    /// A consumer reported its display size for a camera: record it (keyed by
    /// `peer_id`) and reflush the effective size. See `ReportDisplaySize`.
    pub async fn record_display_size(&self, flight_id: u32, peer_id: u32, width: u32, height: u32) {
        match self.get(flight_id).await {
            Some(cam) => cam.record_display_size(peer_id, width, height).await,
            None => return,
        }
        if let Err(e) = self.flush_effective_render_size(flight_id).await {
            warn!(flight_id, error = %e, "display-size record flush failed");
        }
    }

    /// A consumer stopped displaying ONE camera (explicit unsubscribe /
    /// rebind-away): forget its display size for that camera and reflush so the
    /// MAX relaxes. Idempotent; skips the reflush when nothing was held.
    pub async fn forget_display_size(&self, flight_id: u32, peer_id: u32) {
        let removed = match self.get(flight_id).await {
            Some(cam) => cam.forget_display_size(peer_id).await,
            None => return,
        };
        if removed {
            if let Err(e) = self.flush_effective_render_size(flight_id).await {
                warn!(flight_id, error = %e, "display-size forget flush failed");
            }
        }
    }

    /// Forget a peer's reported display size across EVERY camera, reflushing the
    /// ones that held the key. The report (ReportDisplaySize) is NOT
    /// binding-gated — a consumer can report a size for a camera it never bound
    /// a slot to — so the clear must be PEER-scoped, not binding-scoped. A
    /// binding-scoped clear would leave such an entry pinning the effective size
    /// high forever (the v1.6.3 pin-high leak class). Called on graceful
    /// Disconnect and in the dead-peer reaper.
    pub async fn forget_display_size_all(&self, peer_id: u32) {
        let flight_ids: Vec<u32> = self.cameras.read().await.keys().copied().collect();
        for flight_id in flight_ids {
            let removed = match self.get(flight_id).await {
                Some(cam) => cam.forget_display_size(peer_id).await,
                None => continue,
            };
            if removed {
                if let Err(e) = self.flush_effective_render_size(flight_id).await {
                    warn!(flight_id, error = %e, "display-size forget-all flush failed");
                }
            }
        }
    }

    /// A peer forced (or released) this camera to the ring ceiling: record it
    /// (keyed by `peer_id`) and reflush the effective size. See
    /// `SetForceFullResolution`.
    pub async fn set_forced_full_res(&self, flight_id: u32, peer_id: u32, force: bool) {
        match self.get(flight_id).await {
            Some(cam) => cam.set_forced(peer_id, force).await,
            None => return,
        }
        if let Err(e) = self.flush_effective_render_size(flight_id).await {
            warn!(flight_id, error = %e, "force-full-res flush failed");
        }
    }

    /// A peer started (or stopped) recording this camera: record its size
    /// hold and reflush so the plugin sees it. See `SetSizeHold`.
    pub async fn set_size_hold(&self, flight_id: u32, peer_id: u32, hold: bool) {
        match self.get(flight_id).await {
            Some(cam) => cam.set_size_hold(peer_id, hold).await,
            None => return,
        }
        if let Err(e) = self.flush_effective_render_size(flight_id).await {
            warn!(flight_id, error = %e, "size hold flush failed");
        }
    }

    /// A consumer stopped displaying ONE camera (explicit unsubscribe /
    /// rebind-away): forget its force for that camera and reflush so the
    /// ceiling relaxes if it was the last peer forcing it. Mirrors
    /// `forget_display_size`. Idempotent; skips the reflush when nothing was
    /// held.
    pub async fn forget_forced(&self, flight_id: u32, peer_id: u32) {
        let removed = match self.get(flight_id).await {
            Some(cam) => cam.forget_forced(peer_id).await,
            None => return,
        };
        if removed {
            if let Err(e) = self.flush_effective_render_size(flight_id).await {
                warn!(flight_id, error = %e, "force-full-res forget flush failed");
            }
        }
    }

    /// Forget a peer's force across EVERY camera, reflushing the ones that
    /// held the key. Peer-scoped for the same reason as
    /// `forget_display_size_all`: a force can exist for a camera the peer
    /// never bound a slot to, so a binding-scoped clear would leak it forever.
    /// Called on graceful Disconnect and in the dead-peer reaper.
    pub async fn forget_forced_all(&self, peer_id: u32) {
        let flight_ids: Vec<u32> = self.cameras.read().await.keys().copied().collect();
        for flight_id in flight_ids {
            let removed = match self.get(flight_id).await {
                Some(cam) => cam.forget_forced(peer_id).await,
                None => continue,
            };
            if removed {
                if let Err(e) = self.flush_effective_render_size(flight_id).await {
                    warn!(flight_id, error = %e, "force-full-res forget-all flush failed");
                }
            }
        }
    }

    /// A connection named its client (`Resume`). If that client's last
    /// connection left forces or holds behind, this one takes over the ones
    /// it still asks for and the rest are released.
    pub async fn resume_client(&self, peer_id: u32, payload: &ResumePayload) {
        self.peer_clients
            .lock()
            .await
            .insert(peer_id, payload.client_id.clone());
        let departed = self
            .departed_clients
            .lock()
            .await
            .remove(&payload.client_id);
        let Some((old_peer, _)) = departed else {
            return;
        };
        let flight_ids: Vec<u32> = self.cameras.read().await.keys().copied().collect();
        for flight_id in flight_ids {
            let Some(cam) = self.get(flight_id).await else {
                continue;
            };
            let keep_force = payload.forced.contains(&flight_id);
            let keep_hold = payload.held.contains(&flight_id);
            if cam
                .hand_over(old_peer, peer_id, keep_force, keep_hold)
                .await
            {
                if let Err(e) = self.flush_effective_render_size(flight_id).await {
                    warn!(flight_id, error = %e, "resume flush failed");
                }
            }
        }
        info!(
            peer_id,
            old_peer, "client resumed; its force and size holds carried over"
        );
    }

    /// A peer said goodbye: it will not resume, so nothing is kept for it.
    pub async fn forget_client(&self, peer_id: u32) {
        self.peer_clients.lock().await.remove(&peer_id);
    }

    /// A peer's connection is gone (the reaper). Its forces and holds are
    /// released, unless its client named itself, has no other connection
    /// open and forced or held something: then they stay for
    /// `RESUME_GRACE`, for the client's next connection to take over.
    pub async fn depart_peer(&self, peer_id: u32, now: Instant) {
        let client = {
            let mut clients = self.peer_clients.lock().await;
            let client = clients.remove(&peer_id);
            /* A connection that resumed before this one was reaped already
            holds what the client wants. */
            client.filter(|c| !clients.values().any(|other| other == c))
        };
        if let Some(client) = client {
            if self.forces_or_holds_any(peer_id).await {
                let previous = self
                    .departed_clients
                    .lock()
                    .await
                    .insert(client, (peer_id, now + RESUME_GRACE));
                if let Some((older, _)) = previous {
                    self.forget_forced_all(older).await;
                }
                info!(
                    peer_id,
                    grace_s = RESUME_GRACE.as_secs(),
                    "keeping a departed client's force and size holds for its return"
                );
                return;
            }
        }
        self.forget_forced_all(peer_id).await;
    }

    /// Releases the forces and holds of departed clients whose grace ran out.
    pub async fn expire_departed(&self, now: Instant) {
        let expired: Vec<u32> = {
            let mut departed = self.departed_clients.lock().await;
            let expired = departed
                .values()
                .filter(|(_, until)| *until <= now)
                .map(|(peer, _)| *peer)
                .collect();
            departed.retain(|_, (_, until)| *until > now);
            expired
        };
        for peer_id in expired {
            info!(
                peer_id,
                "departed client did not return; releasing its force and size holds"
            );
            self.forget_forced_all(peer_id).await;
        }
    }

    async fn forces_or_holds_any(&self, peer_id: u32) -> bool {
        let cams: Vec<Arc<CameraState>> = self.cameras.read().await.values().cloned().collect();
        for cam in cams {
            if cam.forced_or_held_by(peer_id).await {
                return true;
            }
        }
        false
    }

    /// Operator `SetRenderSize`: set (or clear) the manual cap and reflush the
    /// effective size (min(auto, cap)). The player chose this size, so it
    /// applies at once, past `SHRINK_HOLD`.
    pub async fn set_manual_render_size(
        &self,
        flight_id: u32,
        cap: Option<(u32, u32)>,
    ) -> std::io::Result<()> {
        match self.get(flight_id).await {
            Some(cam) => cam.set_manual_render_cap(cap).await,
            None => return Ok(()),
        }
        self.flush_render_size_at(flight_id, Instant::now(), true)
            .await
    }

    /// Flag a camera for a state broadcast on the consume loop's next tick.
    pub async fn mark_camera_dirty(&self, flight_id: u32) {
        self.dirty_cameras.lock().await.insert(flight_id);
    }

    /// Drain the dirty set (cameras needing a state broadcast to all peers).
    pub async fn take_dirty_cameras(&self) -> Vec<u32> {
        let mut dirty = self.dirty_cameras.lock().await;
        dirty.drain().collect()
    }

    /// The `camera-state-changed` state announcing a destroyed camera: its
    /// identity and limits, with nothing captured, rendered or sent.
    pub async fn destroyed_state(&self, flight_id: u32) -> Option<ProtocolCameraState> {
        let cam = self.get(flight_id).await?;
        Some(ProtocolCameraState {
            flight_id,
            attach: cam.attach,
            lifecycle: CameraLifecycle::Destroyed,
            // Destroyed: nothing is being captured, whatever subscribers linger.
            capture_state: CaptureState::Off,
            kind: cam.kind,
            kerbal_persistent_id: cam.kerbal_persistent_id,
            command_centre: cam.command_centre.clone(),
            crew_location: cam.crew_location(),
            track_mode: cam.track_mode(),
            part_flight_id: cam.part_flight_id,
            part_end_ut: None,
            part_destroyed: None,
            part_name: cam.part_name.clone(),
            part_title: cam.part_title.clone(),
            camera_name: cam.camera_name(),
            vessel_name: cam.vessel_name(),
            layers: Vec::new(),
            operator_layers: Vec::new(),
            render_width: 0,
            render_height: 0,
            operator_width: 0,
            operator_height: 0,
            max_width: Some(cam.max_width),
            max_height: Some(cam.max_height),
            supports_zoom: cam.supports_zoom,
            fov: 0.0,
            fov_min: cam.fov_min,
            fov_max: cam.fov_max,
            supports_pan: cam.supports_pan,
            pan_yaw: 0.0,
            pan_pitch: 0.0,
            pan_yaw_min: cam.pan_yaw_min,
            pan_yaw_max: cam.pan_yaw_max,
            pan_pitch_min: cam.pan_pitch_min,
            pan_pitch_max: cam.pan_pitch_max,
            encoder_bitrate_bps: 0,
            target_bitrate_bps: 0,
            degrade_level: 0.0,
            viewer_quality: None,
            quality_limited_by: None,
            // Nothing is captured or sent for a destroyed camera.
            ..Default::default()
        })
    }

    /// Authoritative protocol-shape snapshot of one camera, merging the
    /// last plugin-reported effective state (render dims, layers, fov,
    /// pan, when the status file has been seen) with the sidecar-owned
    /// control state (viewer quality preset). Used for every
    /// `camera-state-changed` push so each consumer sees the same view.
    /// Falls back to optimistic defaults (effective == requested) before
    /// the first status write, exactly like the Hello snapshot always did.
    pub async fn protocol_state(&self, flight_id: u32) -> Option<ProtocolCameraState> {
        let cam = self.get(flight_id).await?;
        /* What the plugin was told, so a forced camera reports no preset. */
        let ctrl = cam
            .control_for_plugin(&cam.control.lock().await.clone())
            .await;
        let per = {
            let status = self.last_status.lock().await;
            status
                .as_ref()
                .and_then(|s| s.cameras.iter().find(|c| c.flight_id == flight_id).cloned())
        };

        let all_layers = || vec![Layer::Near, Layer::Scaled, Layer::Galaxy];
        let fallback_layers = if ctrl.layers.is_empty() {
            all_layers()
        } else {
            ctrl.layers.clone()
        };
        let (layers, operator_layers) = match &per {
            Some(p) => (p.layers.clone(), p.operator_layers.clone()),
            None => (fallback_layers.clone(), fallback_layers),
        };
        let operator_width = per
            .as_ref()
            .map(|p| p.operator_width)
            .unwrap_or_else(|| ctrl.width.unwrap_or(cam.max_width));
        let operator_height = per
            .as_ref()
            .map(|p| p.operator_height)
            .unwrap_or_else(|| ctrl.height.unwrap_or(cam.max_height));
        let render_width = per
            .as_ref()
            .map(|p| p.render_width)
            .unwrap_or(operator_width);
        let render_height = per
            .as_ref()
            .map(|p| p.render_height)
            .unwrap_or(operator_height);
        let fov = per
            .as_ref()
            .map(|p| p.fov)
            .filter(|f| f.is_finite() && *f > 0.0)
            .unwrap_or_else(|| ctrl.fov.unwrap_or(cam.fov_default));
        let (fov_min, fov_max) = live_fov_limits(
            per.as_ref().and_then(|p| p.fov_min),
            per.as_ref().and_then(|p| p.fov_max),
            &cam,
        );
        let pan_yaw = per
            .as_ref()
            .map(|p| p.pan_yaw)
            .unwrap_or_else(|| ctrl.pan_yaw.unwrap_or(0.0));
        let pan_pitch = per
            .as_ref()
            .map(|p| p.pan_pitch)
            .unwrap_or_else(|| ctrl.pan_pitch.unwrap_or(0.0));

        let viewer_quality = ctrl.viewer_level.and_then(QualityPreset::from_viewer_level);
        let background_capturing = ctrl.capture_fps.is_some();
        let quality_limited_by =
            quality_limited_reason(operator_width, render_width, viewer_quality);
        let stats = cam.stats(&ctrl, self.primary_capture_fps().await).await;

        Some(ProtocolCameraState {
            flight_id,
            attach: cam.attach,
            lifecycle: if cam.destroyed.load(Ordering::Acquire) {
                CameraLifecycle::Destroyed
            } else {
                CameraLifecycle::Active
            },
            kind: cam.kind,
            kerbal_persistent_id: cam.kerbal_persistent_id,
            command_centre: command_centre_with(
                &cam.command_centre,
                per.as_ref().and_then(|p| p.command_targets.as_ref()),
            ),
            command_track: per.as_ref().and_then(|p| p.command_track.clone()),
            capture_state: cam.capture_state_with(background_capturing),
            crew_location: cam.crew_location(),
            track_mode: cam.track_mode(),
            part_flight_id: cam.part_flight_id,
            part_end_ut: per.as_ref().and_then(|p| p.part_end_ut),
            part_destroyed: per.as_ref().and_then(|p| p.part_destroyed),
            part_name: cam.part_name.clone(),
            part_title: cam.part_title.clone(),
            camera_name: cam.camera_name(),
            vessel_name: cam.vessel_name(),
            layers,
            operator_layers,
            render_width,
            render_height,
            operator_width,
            operator_height,
            max_width: Some(cam.max_width),
            max_height: Some(cam.max_height),
            supports_zoom: cam.supports_zoom,
            fov,
            fov_min,
            fov_max,
            supports_pan: cam.supports_pan,
            pan_yaw,
            pan_pitch,
            pan_yaw_min: cam.pan_yaw_min,
            pan_yaw_max: cam.pan_yaw_max,
            pan_pitch_min: cam.pan_pitch_min,
            pan_pitch_max: cam.pan_pitch_max,
            encoder_bitrate_bps: cam.full.encoder_bitrate.load(Ordering::Acquire),
            target_bitrate_bps: cam.target_bitrate_bps.load(Ordering::Acquire),
            degrade_level: cam.current_degrade(),
            viewer_quality,
            quality_limited_by,
            target_capture_fps: stats.target_capture_fps,
            displayed: stats.displayed,
            capture_fps: stats.capture_fps,
            sent_fps: stats.sent_fps,
            keyframes_sent: stats.keyframes_sent,
            keyframe_requests_received: stats.keyframe_requests_received,
            display_size: stats.display_size,
        })
    }
}

/// Why the effective resolution differs from the viewer's request, if it
/// does. Expected width = the operator ceiling scaled by the viewer's
/// preset (1.0 when auto), floored to a multiple of 16 exactly like the plugin's
/// `QualityClamp` does. Anything below that means the adaptive perf
/// machinery is holding the camera down: report `"throttled"` so UIs can
/// mark the feed. The viewer request itself can never push the effective
/// size ABOVE the expectation, so render > expected is impossible by
/// construction (and treated as "not limited" if it ever shows up).
pub fn quality_limited_reason(
    operator_width: u32,
    render_width: u32,
    viewer_quality: Option<QualityPreset>,
) -> Option<String> {
    let scale = viewer_quality.map(|p| p.scale()).unwrap_or(1.0);
    let expected = align_down(((operator_width as f32) * scale) as u32);
    if render_width < expected {
        Some("throttled".to_string())
    } else {
        None
    }
}

/// Read the plugin's `<flight_id>.info.json` next to the ring file.
/// Returns a manifest with empty fields if missing or unparseable —
/// callers fall back to "(no label)" displays. Logging the parse
/// error makes a malformed manifest discoverable without crashing.
async fn read_manifest(shm_dir: &std::path::Path, flight_id: u32) -> InfoManifest {
    let path = shm_dir.join(format!("{flight_id}.info.json"));
    let empty = InfoManifest {
        flight_id,
        lifecycle: CameraLifecycle::Active,
        part_flight_id: None,
        part_name: String::new(),
        part_title: String::new(),
        camera_name: String::new(),
        vessel_name: String::new(),
        supports_zoom: false,
        fov: 0.0,
        fov_min: 0.0,
        fov_max: 0.0,
        supports_pan: false,
        pan_yaw_min: 0.0,
        pan_yaw_max: 0.0,
        pan_pitch_min: 0.0,
        pan_pitch_max: 0.0,
        kind: String::new(),
        kerbal_persistent_id: None,
        site_key: None,
        site_kind: None,
        vantage_persistent_id: None,
        command_created: None,
        command_token: None,
        station_node_name: None,
        station_name: None,
        station_body: None,
        station_latitude: None,
        station_longitude: None,
        station_altitude: None,
        crew_location: None,
    };
    let bytes = match tokio::fs::read(&path).await {
        Ok(b) => b,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return empty,
        Err(e) => {
            warn!(flight_id, path = %path.display(), error = %e, "info manifest read failed");
            return empty;
        }
    };
    match serde_json::from_slice::<InfoManifest>(&bytes) {
        Ok(m) => m,
        Err(e) => {
            warn!(flight_id, path = %path.display(), error = %e, "info manifest parse failed");
            empty
        }
    }
}

/// Manifest `kind` string -> protocol enum. Empty/unrecognised (existing
/// part cameras predate this field) maps to `Part`.
fn camera_kind_from_manifest(kind: &str) -> CameraKind {
    match kind {
        "kerbal" => CameraKind::Kerbal,
        "command" => CameraKind::Command,
        _ => CameraKind::Part,
    }
}

/// Station identity from a `"command"` manifest. `None` for any other
/// kind, or when the plugin wrote no station id.
/// The craft an aim names: a `vessel` aim's craft, or an `orbit` or
/// `positionAt` aim's subject.
fn aim_craft(aim: &CommandAim) -> Option<u32> {
    match aim.kind {
        CommandAimKind::Vessel => aim.persistent_id,
        CommandAimKind::Orbit | CommandAimKind::PositionAt => aim.subject_persistent_id,
        CommandAimKind::Surface | CommandAimKind::Direction => None,
    }
    .filter(|&pid| pid != 0)
}

fn command_centre_from_manifest(m: &InfoManifest) -> Option<CommandCentreInfo> {
    if camera_kind_from_manifest(&m.kind) != CameraKind::Command {
        return None;
    }
    let node_name = m
        .station_node_name
        .clone()
        .or_else(|| m.site_key.clone())
        .filter(|n| !n.is_empty())?;
    let site_key = m
        .site_key
        .clone()
        .filter(|k| !k.is_empty())
        .unwrap_or_else(|| node_name.clone());
    let display_name = m
        .station_name
        .clone()
        .filter(|n| !n.is_empty())
        .unwrap_or_else(|| node_name.clone());
    let site_kind = site_kind_from_manifest(m.site_kind.as_deref(), &site_key);
    Some(CommandCentreInfo {
        station_id: format!("ground:{node_name}"),
        node_name,
        site_key,
        site_kind,
        vantage_persistent_id: m.vantage_persistent_id.unwrap_or_default(),
        display_name,
        body: m.station_body.clone().unwrap_or_default(),
        latitude: m.station_latitude.unwrap_or_default(),
        longitude: m.station_longitude.unwrap_or_default(),
        altitude: m.station_altitude.unwrap_or_default(),
        aim_kind: None,
        subject_persistent_id: 0,
        chosen_persistent_id: 0,
        range_m: None,
        tracking_level: 0,
        ut: None,
        targets: Vec::new(),
        targets_omitted: None,
        created: m.command_created.unwrap_or(false),
        token: m.command_token.clone().filter(|t| !t.is_empty()),
        network: None,
    })
}

/// The static station identity from the manifest with the plugin's latest
/// target, range, level and target list laid over it.
fn command_centre_with(
    info: &Option<CommandCentreInfo>,
    status: Option<&CommandTargetsStatus>,
) -> Option<CommandCentreInfo> {
    let mut out = info.clone()?;
    if let Some(s) = status {
        out.aim_kind = s.aim_kind;
        out.subject_persistent_id = s.subject_persistent_id;
        out.chosen_persistent_id = s.chosen_persistent_id;
        out.range_m = s.range_m;
        out.tracking_level = s.tracking_level;
        out.ut = s.ut;
        out.targets = s.targets.clone();
        out.vantage_persistent_id = s.vantage_persistent_id;
        if let Some(site) = &s.site {
            out.station_id = format!("ground:{}", site.site_key);
            out.node_name = site.site_key.clone();
            out.site_key = site.site_key.clone();
            out.site_kind = site.site_kind;
            out.display_name = if site.display_name.is_empty() {
                site.site_key.clone()
            } else {
                site.display_name.clone()
            };
            out.body = site.body.clone();
            out.latitude = site.latitude;
            out.longitude = site.longitude;
            out.altitude = site.altitude;
        }
        out.network = s.network.clone();
    }
    Some(out)
}

/// Manifest `site_kind` string -> protocol enum. A plugin before 1.12 writes
/// none, so its kind comes from the key's prefix; a launch site reads as a
/// station there, since its key carries no prefix.
fn site_kind_from_manifest(kind: Option<&str>, site_key: &str) -> SiteKind {
    match kind {
        Some("station") => SiteKind::Station,
        Some("launchSite") => SiteKind::LaunchSite,
        Some("surface") => SiteKind::Surface,
        Some("vessel") => SiteKind::Vessel,
        _ if site_key.starts_with("vessel:") => SiteKind::Vessel,
        _ if site_key.starts_with("surface:") => SiteKind::Surface,
        _ => SiteKind::Station,
    }
}

/// Manifest `crew_location` string -> protocol enum. Absent/unrecognised
/// maps to `None` (part cameras never set this field).
fn crew_location_from_manifest(location: Option<&str>) -> Option<CrewLocation> {
    match location {
        Some("seat") => Some(CrewLocation::Seat),
        Some("eva") => Some(CrewLocation::Eva),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::shared_mem::MmapRingConfig;

    #[test]
    fn parse_in_flight_reads_one_zero() {
        assert_eq!(parse_in_flight("1"), Some(true));
        assert_eq!(parse_in_flight("0\n"), Some(false));
        assert_eq!(parse_in_flight(""), None);
        assert_eq!(parse_in_flight("true"), None);
    }

    #[tokio::test]
    async fn poll_in_flight_fires_only_on_change() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let reg = CameraRegistry::new(shm.to_path_buf());
        let path = shm.join(INFLIGHT_FILE);

        // No file yet => None, no change from the initial None cache.
        assert_eq!(reg.poll_in_flight().await, None);

        tokio::fs::write(&path, "1").await.unwrap();
        assert_eq!(reg.poll_in_flight().await, Some(true));
        // Same value re-read => no broadcast.
        assert_eq!(reg.poll_in_flight().await, None);

        tokio::fs::write(&path, "0").await.unwrap();
        assert_eq!(reg.poll_in_flight().await, Some(false));
    }

    /// The plugin's ground station list: broadcast on first read and on
    /// change only, and kept through a missing or half-written file.
    #[tokio::test]
    async fn poll_sites_fires_only_on_change_and_keeps_the_last_list() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let reg = CameraRegistry::new(shm.to_path_buf());
        let path = shm.join(SITES_FILE);

        assert!(reg.poll_sites().await.is_none());
        assert!(reg.last_sites().await.is_none());

        let one = r#"{"stations":[{"nodeName":"KSC","displayName":"Kerbal Space Center","body":"Kerbin","latitude":-0.0972,"longitude":-74.5577,"altitude":64.8,"enabled":true}]}"#;
        tokio::fs::write(&path, one).await.unwrap();
        let first = reg.poll_sites().await.expect("first read broadcasts");
        assert_eq!(first.stations.len(), 1);
        assert_eq!(first.stations[0].node_name, "KSC");
        assert!(first.stations[0].enabled);
        assert!(
            reg.poll_sites().await.is_none(),
            "the same list again is not news"
        );

        tokio::fs::write(&path, "{\"stations\":[{\"nodeName\"")
            .await
            .unwrap();
        assert!(
            reg.poll_sites().await.is_none(),
            "a partial write is skipped"
        );
        tokio::fs::remove_file(&path).await.unwrap();
        assert!(
            reg.poll_sites().await.is_none(),
            "a missing file is skipped"
        );
        assert_eq!(
            reg.last_sites().await,
            Some(first.clone()),
            "and the last list stays for new peers"
        );

        let off = one.replace("\"enabled\":true", "\"enabled\":false");
        tokio::fs::write(&path, off).await.unwrap();
        let changed = reg
            .poll_sites()
            .await
            .expect("a station switched off is news");
        assert!(!changed.stations[0].enabled);
    }

    /// Definitions are news on first read and on change; a request outcome
    /// is sent once, and those already in the file when the sidecar starts
    /// are not sent at all.
    #[tokio::test]
    async fn poll_networks_sends_changes_and_each_outcome_once() {
        let dir = tempfile::tempdir().expect("tempdir");
        let reg = CameraRegistry::new(dir.path().to_path_buf());
        let path = dir.path().join(NETWORKS_FILE);
        assert_eq!(reg.poll_networks().await, NetworksNews::default());
        assert_eq!(reg.last_networks().await, None, "no file, no networks");

        let def = r#"{"networkId":"n1","name":"Polar net","vantages":[{"vantage":{"kind":"station","station":"KSC"},"fallback":true}],"revision":2,"flightId":4294901761}"#;
        let old = r#"{"token":"old","ok":true,"networkId":"n1","atMs":1000}"#;
        let recent = format!(
            r#"{{"token":"recent","ok":true,"networkId":"n1","atMs":{}}}"#,
            unix_ms() - 5_000
        );
        tokio::fs::write(
            &path,
            format!(r#"{{"networks":[{def}],"editable":true,"results":[{old},{recent}]}}"#),
        )
        .await
        .unwrap();
        let first = reg.poll_networks().await;
        let defs = first.definitions.expect("first read is news");
        assert_eq!(defs.networks[0].network_id, "n1");
        assert_eq!(defs.networks[0].flight_id, Some(0xFFFF_0001));
        assert!(defs.networks[0].vantages[0].fallback);
        assert_eq!(defs.editable, Some(true));
        assert_eq!(
            first
                .results
                .iter()
                .map(|r| r.token.as_str())
                .collect::<Vec<_>>(),
            vec!["recent"],
            "on the first read only an outcome from the last moments is sent"
        );

        let fresh = r#"{"token":"t2","ok":false,"code":"stale","text":"changed"}"#;
        tokio::fs::write(
            &path,
            format!(r#"{{"networks":[{def}],"editable":true,"results":[{old},{recent},{fresh}]}}"#),
        )
        .await
        .unwrap();
        let second = reg.poll_networks().await;
        assert!(
            second.definitions.is_none(),
            "same definitions are not news"
        );
        assert_eq!(second.results.len(), 1);
        assert_eq!(second.results[0].code.as_deref(), Some("stale"));
        assert!(reg.poll_networks().await.results.is_empty(), "sent once");

        tokio::fs::write(&path, "{\"networks\":[").await.unwrap();
        assert_eq!(reg.poll_networks().await, NetworksNews::default());
        assert_eq!(reg.last_networks().await, Some(defs));
    }

    /// A retry reuses its token, and the game's new answer to it must still
    /// reach the client that is waiting; a re-read of the same answer must not.
    #[tokio::test]
    async fn poll_networks_sends_a_new_outcome_for_a_reused_token() {
        let dir = tempfile::tempdir().expect("tempdir");
        let reg = CameraRegistry::new(dir.path().to_path_buf());
        let path = dir.path().join(NETWORKS_FILE);
        let at = unix_ms();
        let refused = |at_ms: u64, code: &str| {
            format!(r#"{{"token":"same","ok":false,"code":"{code}","atMs":{at_ms}}}"#)
        };
        let write = |results: Vec<String>| {
            std::fs::write(
                &path,
                format!(r#"{{"networks":[],"results":[{}]}}"#, results.join(",")),
            )
            .unwrap();
        };

        write(vec![refused(at, "full")]);
        assert_eq!(reg.poll_networks().await.results.len(), 1);
        assert!(
            reg.poll_networks().await.results.is_empty(),
            "the same answer is sent once"
        );

        write(vec![refused(at, "full"), refused(at + 1, "badVantage")]);
        let retried = reg.poll_networks().await;
        assert_eq!(retried.results.len(), 1, "only the new answer is news");
        assert_eq!(retried.results[0].token, "same");
        assert_eq!(retried.results[0].code.as_deref(), Some("badVantage"));
    }

    /// A status write whose `captureUt` advanced produces a `settings`
    /// delta carrying the mission-time clock; an identical re-poll produces
    /// no settings (the ~1Hz heartbeat only fires when the clock moves).
    #[tokio::test]
    async fn poll_status_emits_capture_clock_on_change() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let registry = CameraRegistry::new(shm.to_path_buf());
        let status_path = shm.join("global.status.json");

        let write = |ut: f64| {
            std::fs::write(
                &status_path,
                format!(
                    r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[],"throttleMainScreen":false,"captureUt":{ut},"captureEpoch":3,"timeWarpRate":4.0}}"#
                ),
            )
            .unwrap();
        };

        write(1000.0);
        let delta = registry.poll_status().await;
        let settings = delta.settings.expect("first poll emits settings");
        assert_eq!(settings.capture_ut, Some(1000.0));
        assert_eq!(settings.capture_epoch, Some(3));
        assert_eq!(settings.time_warp_rate, Some(4.0));

        /* Identical re-poll: nothing moved, so no settings. */
        let delta = registry.poll_status().await;
        assert!(
            delta.settings.is_none(),
            "unchanged status emits no settings"
        );

        /* UT advances: settings fire again with the new clock. */
        write(1004.0);
        let delta = registry.poll_status().await;
        assert_eq!(
            delta
                .settings
                .expect("advanced UT emits settings")
                .capture_ut,
            Some(1004.0)
        );
    }

    /// The clock is aged from the plugin's write to the send, at the warp
    /// rate, and never by more than the cap.
    #[test]
    fn capture_clock_ages_from_write_to_send() {
        let status: GlobalStatusFile = serde_json::from_str(
            r#"{"kspFps":60.0,"shedLevel":0,"cameras":[],"captureUt":1000.0,"timeWarpRate":4.0,"captureWallMs":50000.0}"#,
        )
        .unwrap();
        assert_eq!(
            settings_from_status_at(&status, 50250.0).capture_ut,
            Some(1001.0)
        );
        assert_eq!(
            settings_from_status_at(&status, 49000.0).capture_ut,
            Some(1000.0)
        );
        assert_eq!(
            settings_from_status_at(&status, 90000.0).capture_ut,
            Some(1006.0)
        );

        let old: GlobalStatusFile = serde_json::from_str(
            r#"{"kspFps":60.0,"shedLevel":0,"cameras":[],"captureUt":1000.0}"#,
        )
        .unwrap();
        assert_eq!(
            settings_from_status_at(&old, 90000.0).capture_ut,
            Some(1000.0)
        );
    }

    const LENS_LEVELS_JSON: &str = r#"{"gameMode":"career","opticsOn":true,"trackingGated":true,"trackingLevel":2,"trackingLensArcsec":4.0,"trackingFovMinDeg":0.32,"trackingLevels":[{"level":1,"lensArcsec":15.0,"fovMinDeg":1.2},{"level":2,"lensArcsec":4.0,"fovMinDeg":0.32},{"level":3,"lensArcsec":1.0,"fovMinDeg":0.08}],"spaceSteps":[{"techId":"scienceTech","techTitle":"Scanning Tech","unlocked":true,"lensArcsec":0.5,"fovMinDeg":0.04},{"techId":"advScienceTech","techTitle":"Advanced Science Tech","unlocked":false,"lensArcsec":0.2,"fovMinDeg":0.016}]}"#;

    #[test]
    fn lens_levels_parse_from_status_into_settings() {
        let status: GlobalStatusFile = serde_json::from_str(&format!(
            r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[],"lensLevels":{LENS_LEVELS_JSON}}}"#
        ))
        .unwrap();
        let lens = settings_from_status_at(&status, 0.0)
            .lens_levels
            .expect("lens levels carried");
        assert_eq!(lens.game_mode, "career");
        assert!(lens.optics_on && lens.tracking_gated);
        assert_eq!(lens.tracking_level, 2);
        assert_eq!(lens.tracking_lens_arcsec, 4.0);
        assert_eq!(lens.tracking_levels.len(), 3);
        assert_eq!(lens.tracking_levels[2].fov_min_deg, 0.08);
        assert_eq!(lens.space_steps.len(), 2);
        assert_eq!(lens.space_steps[0].tech_title, "Scanning Tech");
        assert!(lens.space_steps[0].unlocked && !lens.space_steps[1].unlocked);
    }

    #[test]
    fn lens_levels_absent_goes_out_as_null() {
        let status: GlobalStatusFile =
            serde_json::from_str(r#"{"kspFps":60.0,"shedLevel":0,"cameras":[]}"#).unwrap();
        let settings = settings_from_status_at(&status, 0.0);
        assert_eq!(settings.lens_levels, None);
        assert!(serde_json::to_string(&settings)
            .unwrap()
            .contains("\"lensLevels\":null"));
    }

    /// A lens change (a research unlock, a Tracking Station upgrade) alone
    /// emits a settings delta, with the clock held still.
    #[tokio::test]
    async fn poll_status_emits_settings_on_lens_change() {
        let dir = tempfile::tempdir().expect("tempdir");
        let registry = CameraRegistry::new(dir.path().to_path_buf());
        let status_path = dir.path().join("global.status.json");
        let write = |lens: &str| {
            std::fs::write(
                &status_path,
                format!(r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[],"captureUt":1000.0{lens}}}"#),
            )
            .unwrap();
        };

        write("");
        assert_eq!(
            registry.poll_status().await.settings.unwrap().lens_levels,
            None
        );
        assert!(registry.poll_status().await.settings.is_none());

        write(&format!(r#","lensLevels":{LENS_LEVELS_JSON}"#));
        let lens = registry.poll_status().await.settings.unwrap().lens_levels;
        assert_eq!(lens.unwrap().tracking_level, 2);
        assert!(registry.poll_status().await.settings.is_none());

        write(&format!(
            r#","lensLevels":{}"#,
            LENS_LEVELS_JSON.replace(r#""unlocked":false"#, r#""unlocked":true"#)
        ));
        let lens = registry.poll_status().await.settings.unwrap().lens_levels;
        assert!(lens.unwrap().space_steps[1].unlocked);
        assert!(registry.last_settings().await.lens_levels.is_some());

        /* Back at the main menu the plugin drops the field: a delta clears it. */
        write("");
        let delta = registry.poll_status().await.settings;
        assert_eq!(
            delta.expect("dropping the lenses is a change").lens_levels,
            None
        );
        assert!(registry.last_settings().await.lens_levels.is_none());
    }

    const COMMAND_TRACK_JSON: &str = r#"{"ut":637599435.82,"hasFix":true,"rangeM":11507905.1,"occluded":true,"occluder":"Mun","sunlit":true,"bracketHalfPx":4.2,"frameHeightPx":576,"framingFits":true,"authority":{"owner":"mission-control"},"blank":null,"events":[{"ut":637599435.8,"occluded":false,"occluder":"","sunlit":true,"blank":null},{"ut":637599435.81,"occluded":true,"occluder":"Mun","sunlit":true,"blank":null}]}"#;

    fn per_camera_with(command_track: Option<&str>) -> PerCameraStatus {
        let extra = command_track
            .map(|g| format!(r#","commandTrack":{g}"#))
            .unwrap_or_default();
        serde_json::from_str(&format!(
            r#"{{"flightId":7,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64{extra}}}"#
        ))
        .expect("per-camera status parses")
    }

    #[test]
    fn command_track_parses_when_present() {
        let track = per_camera_with(Some(COMMAND_TRACK_JSON))
            .command_track
            .expect("command track");
        assert!(track.has_fix);
        assert_eq!(track.range_m, Some(11507905.1));
        assert!(track.occluded);
        assert_eq!(track.occluder, "Mun");
        assert_eq!(track.bracket_half_px, Some(4.2));
        assert_eq!(track.frame_height_px, 576);
        let authority = track.authority.expect("authority");
        assert_eq!(authority.owner, "mission-control");
        assert_eq!(track.blank, None);
        assert_eq!(track.events.len(), 2);
        assert!(track.events[1].occluded);
    }

    #[test]
    fn command_track_absent_or_null_is_none() {
        assert!(per_camera_with(None).command_track.is_none());
        assert!(per_camera_with(Some("null")).command_track.is_none());
    }

    /// A standalone track (no authority, no fix) uses the defaults for every
    /// optional field.
    #[test]
    fn command_track_standalone_without_fix_parses() {
        let track = per_camera_with(Some(
            r#"{"ut":1.0,"hasFix":false,"rangeM":null,"bracketHalfPx":null,"frameHeightPx":576,"authority":null,"events":[]}"#,
        ))
        .command_track
        .expect("command track");
        assert!(!track.has_fix);
        assert!(track.range_m.is_none());
        assert!(track.authority.is_none());
        assert!(track.framing_fits, "absent framingFits defaults true");
    }

    /// A malformed command track drops only itself: the rest of the camera's
    /// status still parses.
    #[test]
    fn command_track_malformed_is_tolerated() {
        for bad in [
            r#""nope""#,
            r#"{"ut":1.0,"hasFix":"yes"}"#,
            r#"{"ut":1.0,"authority":{"owner":7}}"#,
        ] {
            let status = per_camera_with(Some(bad));
            assert!(status.command_track.is_none(), "{bad} dropped");
            assert_eq!(status.render_width, 64);
        }
    }

    /// A command track reaches the protocol camera state, re-broadcasts when
    /// it changes, and an identical re-write does not re-broadcast.
    #[tokio::test]
    async fn poll_status_keeps_a_targets_list_first_ut_and_takes_a_revert() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 5_003;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("ring");
        std::fs::write(
            shm.join(format!("{flight_id}.info.json")),
            format!(
                r#"{{"flight_id":{flight_id},"kind":"command","station_id":"ground:KSC","station_node_name":"KSC","station_name":"Kerbal Space Center"}}"#
            ),
        )
        .unwrap();
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let status_path = shm.join("global.status.json");
        let write = |ut: f64| {
            std::fs::write(
                &status_path,
                format!(
                    r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[{{"flightId":{flight_id},"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{{"ut":{ut},"subjectPersistentId":42,"rangeM":100.0,"trackingLevel":3,"targets":[]}}}}]}}"#
                ),
            )
            .unwrap();
        };
        let snapshot_ut = || async {
            registry
                .list()
                .await
                .iter()
                .find(|c| c.flight_id == flight_id)
                .and_then(|c| c.command_centre.as_ref())
                .and_then(|c| c.ut)
        };

        write(100.0);
        registry.poll_status().await;
        write(105.0);
        assert!(
            registry.poll_status().await.changed_cameras.is_empty(),
            "a later UT on the same list does not re-broadcast"
        );
        assert_eq!(
            snapshot_ut().await,
            Some(100.0),
            "and the snapshot keeps the first UT"
        );

        write(50.0);
        let delta = registry.poll_status().await;
        let ut = delta
            .changed_cameras
            .first()
            .and_then(|c| c.command_centre.as_ref())
            .and_then(|c| c.ut);
        assert_eq!(
            ut,
            Some(50.0),
            "a revert re-broadcasts the list at the UT the game is at"
        );
        assert_eq!(snapshot_ut().await, Some(50.0));
    }

    #[tokio::test]
    async fn poll_status_broadcasts_command_track_changes_only() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 5_002;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let status_path = shm.join("global.status.json");

        let write = |track: &str| {
            std::fs::write(
                &status_path,
                format!(
                    r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[{{"flightId":{flight_id},"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandTrack":{track}}}]}}"#
                ),
            )
            .unwrap();
        };

        write(COMMAND_TRACK_JSON);
        let delta = registry.poll_status().await;
        let state = delta
            .changed_cameras
            .first()
            .expect("first poll broadcasts");
        assert_eq!(
            state.command_track.as_ref().map(|t| t.occluder.as_str()),
            Some("Mun")
        );
        let json = serde_json::to_value(state).unwrap();
        assert_eq!(
            json["commandTrack"]["authority"]["owner"],
            "mission-control"
        );
        assert_eq!(json["commandTrack"]["bracketHalfPx"], 4.2);

        write(COMMAND_TRACK_JSON);
        assert!(
            registry.poll_status().await.changed_cameras.is_empty(),
            "an equal command track does not re-broadcast"
        );

        write(
            &COMMAND_TRACK_JSON
                .replace(r#""ut":637599435.82"#, r#""ut":637599436.82"#)
                .replace(r#""rangeM":11507905.1"#, r#""rangeM":11507910.4"#)
                .replace(r#""bracketHalfPx":4.2"#, r#""bracketHalfPx":4.3"#),
        );
        assert!(
            registry.poll_status().await.changed_cameras.is_empty(),
            "a later ut with sub-visible range and bracket drift does not re-broadcast"
        );

        write(&COMMAND_TRACK_JSON.replace(r#""bracketHalfPx":4.2"#, r#""bracketHalfPx":6.0"#));
        assert_eq!(
            registry.poll_status().await.changed_cameras.len(),
            1,
            "a visible bracket change re-broadcasts"
        );

        write(&COMMAND_TRACK_JSON.replace(
            r#""blank":null,"events""#,
            r#""blank":"Waiting for mission control","events""#,
        ));
        let delta = registry.poll_status().await;
        assert_eq!(
            delta.changed_cameras[0]
                .command_track
                .as_ref()
                .and_then(|t| t.blank.as_deref()),
            Some("Waiting for mission control")
        );

        let snapshot = registry.protocol_state(flight_id).await.expect("state");
        assert!(
            snapshot.command_track.is_some(),
            "snapshot carries the track"
        );
    }

    /// The linked track_mode contract: a kOS proposal echoed up the status
    /// channel is adopted into the authoritative ControlState (UP convergence);
    /// the same report is consumed exactly once (no re-adopt loop); a browser
    /// set supersedes and a STALE kOS echo can't revert it (no oscillation); a
    /// genuinely NEW kOS report is adopted (last-setter wins the mode).
    #[tokio::test]
    async fn poll_status_adopts_kos_track_report_with_no_oscillation() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 5_001;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let status_path = shm.join("global.status.json");
        let cam = registry.get(flight_id).await.expect("attached");

        let write = |track_mode: u32, seq: u32| {
            std::fs::write(
                &status_path,
                format!(
                    r#"{{"kspFps":60.0,"shedLevel":0,"throttleMainScreen":false,"cameras":[{{"flightId":{flight_id},"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"trackMode":{track_mode},"trackReportSeq":{seq}}}]}}"#
                ),
            )
            .unwrap();
        };

        // No report yet (seq 0): not tracking.
        write(0, 0);
        registry.poll_status().await;
        assert_eq!(cam.track_mode(), TrackMode::None);

        // kOS reports active-vessel (seq 1): adopted, published, track_seq bumped.
        write(1, 1);
        registry.poll_status().await;
        assert_eq!(
            cam.track_mode(),
            TrackMode::ActiveVessel,
            "kOS report adopted"
        );
        let seq_after_adopt = cam.control.lock().await.track_seq;
        assert!(
            seq_after_adopt >= 1,
            "adopt bumps track_seq (plugin edge-trigger)"
        );

        // Same report re-polled: consumed once, no re-adopt, no extra bump.
        write(1, 1);
        registry.poll_status().await;
        assert_eq!(
            cam.control.lock().await.track_seq,
            seq_after_adopt,
            "an already-consumed report must not re-adopt"
        );

        // Browser set: authoritative, supersedes.
        registry
            .apply_track_target(flight_id, TrackMode::Target)
            .await
            .unwrap();
        assert_eq!(cam.track_mode(), TrackMode::Target);

        // The plugin keeps echoing the STALE kOS report (seq 1) until its next
        // kOS set; re-polling must NOT revert the browser's Target. No oscillation.
        write(1, 1);
        registry.poll_status().await;
        assert_eq!(
            cam.track_mode(),
            TrackMode::Target,
            "a stale kOS echo must not revert a browser set"
        );

        // A genuinely NEW kOS report (seq 2) IS adopted (last-setter wins).
        write(1, 2);
        registry.poll_status().await;
        assert_eq!(
            cam.track_mode(),
            TrackMode::ActiveVessel,
            "a new kOS report is adopted after the browser set"
        );
    }

    /// `read_manifest` returns `Destroyed` when info.json has
    /// `lifecycle: "destroyed"` — the tombstone the plugin writes on part
    /// destruction. This is the primitive the rescan detection loop calls
    /// on every existing camera at ~1Hz.
    #[tokio::test]
    async fn read_manifest_detects_destroyed_lifecycle() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 9_001;

        let content = format!(
            r#"{{"lifecycle":"destroyed","flight_id":{flight_id},"part_flight_id":4000000001,"part_name":"testPart","part_title":"Test Camera","camera_name":"Cam 1","vessel_name":"Kerbal X","supports_zoom":false,"fov":60.0,"fov_min":10.0,"fov_max":90.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
        );
        tokio::fs::write(shm.join(format!("{flight_id}.info.json")), content)
            .await
            .unwrap();

        let manifest = read_manifest(shm, flight_id).await;
        assert_eq!(
            manifest.lifecycle,
            CameraLifecycle::Destroyed,
            "read_manifest should return Destroyed when info.json has lifecycle=destroyed"
        );
        assert_eq!(manifest.part_flight_id, Some(4_000_000_001));
    }

    /// Missing info.json (normal teardown — plugin deletes it entirely)
    /// defaults to `Active`. The sidecar then drops the camera silently
    /// via the ring-disappearance retain path; no broadcast needed.
    #[tokio::test]
    async fn read_manifest_missing_defaults_to_active() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        // No file written.
        let manifest = read_manifest(shm, 9_002).await;
        assert_eq!(
            manifest.lifecycle,
            CameraLifecycle::Active,
            "missing info.json should default to Active (normal teardown path)"
        );
    }

    /// Unknown / future lifecycle values that serde can't map to a known
    /// variant cause a parse error. The error path returns the `empty`
    /// manifest (lifecycle = Active) for forward compatibility.
    #[tokio::test]
    async fn unknown_lifecycle_defaults_to_active() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 9_003;

        let content = format!(
            r#"{{"lifecycle":"future-unknown-value","flight_id":{flight_id},"part_name":"","part_title":"","camera_name":"","vessel_name":"","supports_zoom":false,"fov":0.0,"fov_min":0.0,"fov_max":0.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
        );
        tokio::fs::write(shm.join(format!("{flight_id}.info.json")), content)
            .await
            .unwrap();

        let manifest = read_manifest(shm, flight_id).await;
        assert_eq!(
            manifest.lifecycle,
            CameraLifecycle::Active,
            "unknown lifecycle in info.json should be treated as Active"
        );
    }

    /// Helper: attach one camera with a large max so display reports up to
    /// 512 fit without the max-dim clamp, and hand back the live CameraState.
    /// Keeps the TempDir alive for the caller's lifetime.
    async fn attach_camera_for_tracker(flight_id: u32) -> (tempfile::TempDir, Arc<CameraState>) {
        attach_camera_sized(flight_id, 1024, 1024).await
    }

    async fn attach_camera_sized(
        flight_id: u32,
        max_width: u32,
        max_height: u32,
    ) -> (tempfile::TempDir, Arc<CameraState>) {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width,
            max_height,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("create ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let cam = registry.get(flight_id).await.expect("camera attached");
        (dir, cam)
    }

    /// The configured capture size fixes the shape: a box-shaped report from
    /// an older client gets the 16:9 picture that covers it, never its own shape.
    #[tokio::test]
    async fn render_size_keeps_the_configured_aspect() {
        let (_dir, cam) = attach_camera_sized(7_050, 1280, 720).await;
        cam.record_display_size(1, 1024, 400).await;
        assert_eq!(cam.effective_render_size().await, Some((1024, 576)));

        cam.record_display_size(1, 512, 192).await;
        assert_eq!(cam.effective_render_size().await, Some((512, 288)));

        /* A tall phone box needs a picture wider than the ring; it scales down
        to the ring at the same shape. */
        cam.record_display_size(1, 400, 800).await;
        assert_eq!(cam.effective_render_size().await, Some((1280, 720)));
    }

    /// Mixed viewers: the per-axis max of their boxes is covered at the
    /// configured aspect, so no viewer reshapes the stream for the others.
    #[tokio::test]
    async fn mixed_viewer_boxes_keep_the_configured_aspect() {
        let (_dir, cam) = attach_camera_sized(7_051, 1920, 1080).await;
        cam.record_display_size(1, 640, 360).await;
        cam.record_display_size(2, 300, 500).await;
        assert_eq!(cam.effective_render_size().await, Some((912, 512)));
    }

    /// A manual cap of another shape bounds the size but not the shape.
    #[tokio::test]
    async fn manual_cap_keeps_the_configured_aspect() {
        let (_dir, cam) = attach_camera_sized(7_052, 1280, 720).await;
        cam.set_manual_render_cap(Some((640, 480))).await;
        assert_eq!(cam.effective_render_size().await, Some((624, 352)));

        cam.record_display_size(1, 1024, 576).await;
        assert_eq!(cam.effective_render_size().await, Some((624, 352)));
    }

    /// The sizes a phone tile asks for, and the sizes at a ring max, all arrive
    /// as multiples of 16 at the configured shape.
    #[tokio::test]
    async fn every_requested_size_is_sixteen_aligned() {
        let (_dir, cam) = attach_camera_sized(7_053, 1024, 576).await;
        cam.record_display_size(1, 432, 244).await;
        assert_eq!(cam.effective_render_size().await, Some((480, 272)));
        cam.record_display_size(1, 434, 244).await;
        assert_eq!(cam.effective_render_size().await, Some((480, 272)));
        cam.record_display_size(1, 3, 3).await;
        assert_eq!(cam.effective_render_size().await, Some((256, 144)));
        cam.record_display_size(1, 1024, 576).await;
        assert_eq!(cam.effective_render_size().await, Some((1024, 576)));
        cam.record_display_size(1, 4000, 4000).await;
        assert_eq!(cam.effective_render_size().await, Some((1024, 576)));

        let (_dir2, full_hd) = attach_camera_sized(7_054, 1920, 1080).await;
        full_hd.record_display_size(1, 1920, 1080).await;
        assert_eq!(full_hd.effective_render_size().await, Some((1920, 1072)));

        let (_dir3, low) = attach_camera_sized(7_055, 640, 360).await;
        low.record_display_size(1, 640, 360).await;
        assert_eq!(low.effective_render_size().await, Some((624, 352)));
    }

    /// Auto-resolution aggregates each consumer's reported display size as the
    /// per-dimension MAX across live consumers (meet-the-minimum-need).
    #[tokio::test]
    async fn display_size_tracker_takes_max_across_consumers() {
        let (_dir, cam) = attach_camera_for_tracker(7_001).await;
        cam.record_display_size(1, 200, 200).await;
        cam.record_display_size(2, 512, 512).await;
        assert_eq!(cam.effective_render_size().await, Some((512, 512)));
    }

    /// THE clear-on-departure regression guard (the v1.6.3 leak was a missed
    /// clear): forgetting the large consumer must RELAX the effective size back
    /// down, not leave it pinned high.
    #[tokio::test]
    async fn display_size_relaxes_when_large_consumer_departs() {
        let (_dir, cam) = attach_camera_for_tracker(7_002).await;
        cam.record_display_size(1, 200, 200).await;
        cam.record_display_size(2, 512, 512).await;
        assert_eq!(cam.effective_render_size().await, Some((512, 512)));

        cam.forget_display_size(2).await;
        assert_eq!(
            cam.effective_render_size().await,
            Some((208, 208)),
            "effective size must relax after the large consumer departs (clear-on-departure)"
        );

        // Last consumer gone -> no auto demand at all.
        cam.forget_display_size(1).await;
        assert_eq!(cam.effective_render_size().await, None);
    }

    /// CRITICAL clear-on-departure guard for the UNBOUND path: a consumer can
    /// report a display size for a camera it never bound a slot to (the report
    /// is not binding-gated), so the clear MUST be peer-scoped, not
    /// binding-scoped — otherwise that entry pins the effective size high
    /// forever (the v1.6.3 leak class). `forget_display_size_all(peer)` sweeps
    /// EVERY camera holding the peer's key.
    #[tokio::test]
    async fn forget_display_size_all_sweeps_every_camera_for_the_peer() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 1024,
            max_height: 1024,
        };
        for id in [7_101u32, 7_102u32] {
            MmapFrameRing::create(&shm.join(format!("{id}.ring")), cfg).expect("create ring");
        }
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let cam_a = registry.get(7_101).await.expect("cam a");
        let cam_b = registry.get(7_102).await.expect("cam b");

        // Peer 1 reported a size on BOTH cameras (as if via the data channel);
        // neither is necessarily a bound slot.
        cam_a.record_display_size(1, 512, 512).await;
        cam_b.record_display_size(1, 256, 256).await;
        assert_eq!(cam_a.effective_render_size().await, Some((512, 512)));
        assert_eq!(cam_b.effective_render_size().await, Some((256, 256)));

        // Peer 1 departs — the peer-scoped sweep must clear it everywhere.
        registry.forget_display_size_all(1).await;
        assert_eq!(
            cam_a.effective_render_size().await,
            None,
            "unbound-camera report must be cleared by the peer sweep (no pin-high leak)"
        );
        assert_eq!(cam_b.effective_render_size().await, None);
    }

    /// A degenerate 0x0 (or sub-2) report — a display:none / not-yet-laid-out
    /// tile reporting offsetWidth 0 — is NO DEMAND, not a real 0x0 render
    /// target. As the sole consumer it must resolve to None (plugin default),
    /// never Some((0,0)).
    #[tokio::test]
    async fn zero_size_report_is_no_demand() {
        let (_dir, cam) = attach_camera_for_tracker(7_004).await;
        cam.record_display_size(1, 0, 0).await;
        assert_eq!(cam.effective_render_size().await, None);

        // A prior real size followed by a 0x0 report relaxes back to no demand.
        cam.record_display_size(1, 512, 512).await;
        assert_eq!(cam.effective_render_size().await, Some((512, 512)));
        cam.record_display_size(1, 0, 0).await;
        assert_eq!(cam.effective_render_size().await, None);
    }

    /// With no keyframe yet, a request is served by the very next encode.
    #[test]
    fn keyframe_request_with_no_recent_keyframe_is_served_at_once() {
        let mut gate = KeyframeGate::default();
        let t0 = Instant::now();
        assert!(!gate.take(t0), "nothing asked");
        gate.request();
        assert!(gate.take(t0));
        assert!(!gate.pending());
    }

    /// Requests inside the gap are held, not dropped, however many arrive, and
    /// one IDR serves them all as soon as the gap ends.
    #[test]
    fn keyframe_requests_inside_the_gap_wait_for_it_and_coalesce() {
        let mut gate = KeyframeGate::default();
        let t0 = Instant::now();
        gate.request();
        assert!(gate.take(t0));

        for ms in [10, 300, 600] {
            gate.request();
            assert!(
                !gate.take(t0 + Duration::from_millis(ms)),
                "inside the gap at {ms} ms"
            );
            assert!(gate.pending(), "still owed at {ms} ms");
        }
        assert!(gate.take(t0 + MIN_KEYFRAME_GAP), "served when the gap ends");
        assert!(
            !gate.take(t0 + MIN_KEYFRAME_GAP * 3),
            "the three requests made one IDR"
        );
    }

    /// A viewer that discards withheld frames, or what came before a restart,
    /// can decode the new run only from a keyframe at its start.
    #[test]
    fn a_run_starts_after_withheld_frames_and_at_a_restart() {
        let mut run = FrameRun::default();
        assert!(!run.note(true, 0), "the first frame starts no run");
        assert!(!run.note(true, 0));
        assert!(
            run.note(false, 0),
            "the first picture after withheld frames"
        );
        assert!(!run.note(false, 0));
        assert!(run.note(false, 4), "a restart");
        assert!(!run.note(false, 4));
        assert!(!run.note(true, 5), "a withheld frame starts nothing");
        assert!(run.note(false, 5));

        let mut fresh = FrameRun::default();
        assert!(
            !fresh.note(false, 3),
            "a camera's first frame already opens with a keyframe"
        );
    }

    /// The keyframe at a run's start does not wait out a gap begun by an
    /// earlier keyframe, but run starts themselves keep the gap between them.
    #[test]
    fn a_run_start_keyframe_skips_the_gap_once_per_gap() {
        let mut gate = KeyframeGate::default();
        let t0 = Instant::now();
        gate.note_sent(t0);
        gate.request_run_start();
        assert!(
            gate.take(t0 + Duration::from_millis(200)),
            "not held back by the last keyframe"
        );

        gate.request_run_start();
        assert!(
            !gate.take(t0 + Duration::from_millis(400)),
            "a second run start inside the gap waits"
        );
        assert!(gate.pending());
        assert!(gate.take(t0 + Duration::from_millis(1200)));

        gate.request();
        assert!(
            !gate.take(t0 + Duration::from_millis(1300)),
            "an ordinary request still keeps the gap"
        );
    }

    /// The gap runs from any keyframe the camera sent, and that keyframe
    /// answers whatever was pending before it.
    #[test]
    fn a_periodic_keyframe_answers_pending_requests_and_starts_the_gap() {
        let mut gate = KeyframeGate::default();
        let t0 = Instant::now();
        gate.note_sent(t0);
        gate.request();
        assert!(
            !gate.take(t0 + Duration::from_millis(500)),
            "inside the gap"
        );
        gate.note_sent(t0 + Duration::from_millis(700));
        assert!(!gate.pending(), "the periodic IDR answered it");
        assert!(!gate.take(t0 + MIN_KEYFRAME_GAP * 2));

        gate.request();
        assert!(
            !gate.take(t0 + Duration::from_millis(1500)),
            "the gap restarted at the periodic IDR"
        );
        assert!(gate.take(t0 + Duration::from_millis(1700)));
    }

    /// Every source reaches the encode path through the camera, so one camera
    /// takes at most one forced IDR per gap whoever asks.
    #[tokio::test]
    async fn camera_keyframe_requests_share_one_gap() {
        let (_dir, cam) = attach_camera_for_tracker(7_010).await;
        let t0 = Instant::now();
        cam.request_keyframe();
        assert!(cam.full.take_keyframe_request(t0));
        cam.request_keyframe();
        cam.begin_ramp();
        assert!(!cam
            .full
            .take_keyframe_request(t0 + Duration::from_millis(200)));
        assert!(cam.full.take_keyframe_request(t0 + MIN_KEYFRAME_GAP));
    }

    /// A small but real box (a phone's half-width tile, an older client's
    /// 16x10 report) still counts as demand, raised to a size every encoder
    /// accepts rather than dropped to the plugin default.
    #[tokio::test]
    async fn small_size_report_is_raised_to_the_encodable_minimum() {
        let (_dir, cam) = attach_camera_sized(7_007, 1280, 720).await;
        cam.record_display_size(1, 170, 96).await;
        assert_eq!(cam.effective_render_size().await, Some((256, 144)));

        cam.record_display_size(1, 16, 10).await;
        assert_eq!(cam.effective_render_size().await, Some((256, 144)));

        /* The larger viewer still wins the max. */
        cam.record_display_size(2, 320, 180).await;
        assert_eq!(cam.effective_render_size().await, Some((368, 208)));
    }

    /// A thin strip (a tile mid collapse) is covered at the ring's shape
    /// before the floor applies, so it asks for what covers it, never the
    /// ring max that raising it at its own shape would reach.
    #[tokio::test]
    async fn a_thin_box_does_not_inflate_to_the_ring_max() {
        let (_dir, cam) = attach_camera_sized(7_011, 1280, 720).await;
        cam.record_display_size(1, 400, 20).await;
        assert_eq!(cam.effective_render_size().await, Some((400, 224)));
        cam.record_display_size(1, 20, 400).await;
        assert_eq!(cam.effective_render_size().await, Some((736, 416)));
        cam.record_display_size(1, 200, 4).await;
        assert_eq!(cam.effective_render_size().await, Some((256, 144)));
    }

    /// No path asks for a render under `MIN_ENCODE_DIMENSION` on either side:
    /// the smallest accepted report, a tiny manual cap and a cap on a wide
    /// ring all come out at least that size, at the ring's aspect.
    #[tokio::test]
    async fn render_size_never_goes_under_the_encodable_minimum() {
        let min = MIN_ENCODE_DIMENSION;
        let (_dir, cam) = attach_camera_sized(7_008, 1280, 720).await;
        cam.record_display_size(1, min, min).await;
        let (w, h) = cam.effective_render_size().await.expect("demand");
        assert_eq!((w, h), (256, 144), "the smallest aligned size at the shape");

        cam.set_manual_render_cap(Some((32, 16))).await;
        let (w, h) = cam.effective_render_size().await.expect("capped");
        assert!(w >= min && h >= min, "a tiny cap is lifted: {w}x{h}");
        assert_eq!((w % 16, h % 16), (0, 0));
        assert!(
            (w as f64 / h as f64 - 16.0 / 9.0).abs() < 0.02,
            "at the ring's aspect: {w}x{h}"
        );

        cam.forget_display_size(1).await;
        let (w, h) = cam.effective_render_size().await.expect("cap alone");
        assert!(w >= min && h >= min, "a cap with no viewer: {w}x{h}");

        let (_dir2, wide) = attach_camera_sized(7_009, 2048, 256).await;
        wide.set_manual_render_cap(Some((100, 10))).await;
        assert_eq!(wide.effective_render_size().await, Some((1024, 128)));
    }

    /// With background capture disabled (ceiling 0 — the default, and what an older plugin
    /// reports) NO camera is ever asked for a reduced rate, displayed or not.
    /// This is the "default changes nothing" guarantee.
    #[tokio::test]
    async fn background_disabled_never_requests_a_reduced_rate() {
        let (_dir, cam) = attach_camera_for_tracker(7_101).await;
        assert_eq!(cam.requested_capture_fps(0.0).await, None, "undisplayed");
        cam.record_display_size(1, 512, 512).await;
        assert_eq!(cam.requested_capture_fps(0.0).await, None, "displayed");
    }

    /// Background capture's discriminator is DISPLAY DEMAND, not subscription: a
    /// subscribed camera nobody is showing runs background capture, and showing it promotes it
    /// back to the primary rate.
    #[tokio::test]
    async fn undisplayed_camera_runs_background_and_promotes_on_demand() {
        let (_dir, cam) = attach_camera_for_tracker(7_102).await;

        assert_eq!(
            cam.requested_capture_fps(2.0).await,
            Some(2.0),
            "nothing displaying it -> background capture at the ceiling"
        );

        cam.record_display_size(1, 640, 360).await;
        assert_eq!(
            cam.requested_capture_fps(2.0).await,
            None,
            "displayed -> primary rate"
        );

        cam.record_display_size(1, 0, 0).await;
        assert_eq!(
            cam.requested_capture_fps(2.0).await,
            Some(2.0),
            "display gone -> back to background capture"
        );
    }

    /// A forced feed (e.g. a full-resolution recording) has no visible tile but
    /// must NOT be background-captured — it is genuinely being consumed.
    #[tokio::test]
    async fn forced_feed_counts_as_displayed() {
        let (_dir, cam) = attach_camera_for_tracker(7_103).await;
        assert_eq!(cam.requested_capture_fps(2.0).await, Some(2.0));
        cam.set_forced(1, true).await;
        assert_eq!(
            cam.requested_capture_fps(2.0).await,
            None,
            "a forced feed is being consumed, so it runs at the primary rate"
        );
        cam.set_forced(1, false).await;
        assert_eq!(cam.requested_capture_fps(2.0).await, Some(2.0));
    }

    fn bare_track(name: &str) -> Arc<VideoTrack> {
        use webrtc::rtp_transceiver::rtp_codec::RTCRtpCodecCapability;
        Arc::new(VideoTrack::new(
            RTCRtpCodecCapability {
                mime_type: "video/H264".to_owned(),
                ..Default::default()
            },
            "video".to_owned(),
            name.to_owned(),
            None,
        ))
    }

    /// A move waits on the destination tier, which is asked for a keyframe,
    /// while the viewer stays on the tier it is on.
    #[tokio::test]
    async fn a_tier_move_waits_on_the_destination_keyframe() {
        let (_dir, cam) = attach_camera_for_tracker(7_201).await;
        let track = bare_track("t");
        cam.add_track(track.clone()).await;
        assert!(!cam.reduced.wanted().await);

        assert!(cam.set_track_tier(&track, Tier::Reduced).await);
        assert_eq!(cam.tier_of(&track).await, Some(Tier::Full));
        assert!(cam.reduced.wanted().await);
        assert!(cam.reduced.keyframe_gate.lock().unwrap().pending());
        assert!(!cam.full.keyframe_gate.lock().unwrap().pending());

        let moved = cam.reduced.take_pending().await;
        assert_eq!(moved.len(), 1);
        assert!(cam.move_track(&moved[0], Tier::Reduced).await);
        assert_eq!(cam.tier_of(&track).await, Some(Tier::Reduced));
        assert!(!cam.full.wanted().await);
        assert_eq!(
            cam.subscribers.load(Ordering::Acquire),
            1,
            "a move is not a new viewer"
        );
    }

    /// Asking for the tier a viewer is already on cancels its pending move.
    #[tokio::test]
    async fn moving_back_before_the_keyframe_cancels_the_move() {
        let (_dir, cam) = attach_camera_for_tracker(7_202).await;
        let track = bare_track("t");
        cam.add_track(track.clone()).await;
        cam.set_track_tier(&track, Tier::Reduced).await;
        assert!(cam.set_track_tier(&track, Tier::Full).await);
        assert!(!cam.reduced.wanted().await);
        assert!(cam.reduced.take_pending().await.is_empty());
    }

    /// A viewer leaving mid-move is forgotten by both tiers, and the move
    /// lands nowhere.
    #[tokio::test]
    async fn a_viewer_leaving_mid_move_is_not_moved() {
        let (_dir, cam) = attach_camera_for_tracker(7_203).await;
        let track = bare_track("t");
        cam.add_track(track.clone()).await;
        cam.set_track_tier(&track, Tier::Reduced).await;
        assert_eq!(cam.remove_track(&track).await, 0);
        assert!(!cam.reduced.wanted().await);
        assert!(!cam.move_track(&track, Tier::Reduced).await);
        assert_eq!(cam.tier_of(&track).await, None);
        assert!(!cam.set_track_tier(&track, Tier::Full).await, "not fed");
    }

    /// One viewer's keyframe request reaches only the tier feeding it.
    #[tokio::test]
    async fn a_viewer_keyframe_request_goes_to_its_own_tier() {
        let (_dir, cam) = attach_camera_for_tracker(7_204).await;
        let slow = bare_track("slow");
        let fast = bare_track("fast");
        cam.add_track(slow.clone()).await;
        cam.add_track(fast.clone()).await;
        assert!(cam.move_track(&slow, Tier::Reduced).await);

        cam.request_keyframe_for(&slow).await;
        assert!(cam.reduced.keyframe_gate.lock().unwrap().pending());
        assert!(!cam.full.keyframe_gate.lock().unwrap().pending());
        cam.request_keyframe_for(&fast).await;
        assert!(cam.full.keyframe_gate.lock().unwrap().pending());
    }

    /// Published state: Off when nobody subscribes, Hum when capturing in the background, Ramping
    /// between promotion and the keyframe, Full once renderable.
    #[tokio::test]
    async fn capture_state_reports_the_promotion_sequence() {
        let (_dir, cam) = attach_camera_for_tracker(7_104).await;

        assert_eq!(
            cam.capture_state_with(false),
            CaptureState::Off,
            "no subscribers -> Off, whatever else is true"
        );

        use webrtc::rtp_transceiver::rtp_codec::RTCRtpCodecCapability;
        let track = Arc::new(VideoTrack::new(
            RTCRtpCodecCapability {
                mime_type: "video/H264".to_owned(),
                ..Default::default()
            },
            "video".to_owned(),
            "kerbcast-7104".to_owned(),
            None,
        ));
        cam.add_track(track).await;

        assert_eq!(cam.capture_state_with(true), CaptureState::Background);
        assert_eq!(cam.capture_state_with(false), CaptureState::Full);

        // Promotion: renderable only once a keyframe has actually gone out, so
        // the state stays honest instead of claiming Full while undecodable.
        cam.begin_ramp();
        assert_eq!(cam.capture_state_with(false), CaptureState::Ramping);
        let now = Instant::now();
        assert!(
            cam.full.take_keyframe_request(now),
            "promotion asks for an IDR"
        );
        assert!(
            !cam.full.take_keyframe_request(now + MIN_KEYFRAME_GAP * 2),
            "the request is consumed, not re-armed every encode"
        );
        assert_eq!(
            cam.capture_state_with(false),
            CaptureState::Ramping,
            "still ramping until the keyframe is actually emitted"
        );
        cam.finish_ramp();
        assert_eq!(cam.capture_state_with(false), CaptureState::Full);
    }

    /// Nobody asking = no background capture, whatever headroom the operator permits. This is
    /// what lets one install serve a plain viewer and background capture-wanting consumer
    /// with no configuration on either side.
    #[tokio::test]
    async fn no_request_means_no_background_however_generous_the_ceiling() {
        let dir = tempfile::tempdir().expect("tempdir");
        let reg = CameraRegistry::new(dir.path().to_path_buf());
        assert_eq!(reg.requested_background_fps().await, 0.0);
        assert_eq!(
            reg.effective_background_fps().await,
            0.0,
            "no consumer asked, so nothing runs background capture"
        );
    }

    /// MAX across consumers, and the operator ceiling caps the result.
    #[tokio::test]
    async fn background_requests_aggregate_by_max_and_clamp_to_the_ceiling() {
        let dir = tempfile::tempdir().expect("tempdir");
        let reg = CameraRegistry::new(dir.path().to_path_buf());

        assert!(
            reg.set_background_request(1, 1.0).await,
            "first request changes it"
        );
        assert!(
            reg.set_background_request(2, 4.0).await,
            "a higher request wins"
        );
        assert_eq!(reg.requested_background_fps().await, 4.0);

        assert!(
            !reg.set_background_request(3, 2.0).await,
            "a lower request doesn't move the max"
        );
        assert_eq!(reg.requested_background_fps().await, 4.0);

        // Ceiling unset (no plugin status yet) means no headroom, so nothing
        // runs background capture no matter how loudly consumers ask.
        assert_eq!(reg.background_ceiling_fps().await, 0.0);
        assert_eq!(reg.effective_background_fps().await, 0.0);
    }

    /// Zero withdraws a request rather than pinning it at zero.
    #[tokio::test]
    async fn zero_withdraws_a_background_request() {
        let dir = tempfile::tempdir().expect("tempdir");
        let reg = CameraRegistry::new(dir.path().to_path_buf());
        reg.set_background_request(1, 3.0).await;
        assert_eq!(reg.requested_background_fps().await, 3.0);
        assert!(reg.set_background_request(1, 0.0).await, "0 withdraws");
        assert_eq!(reg.requested_background_fps().await, 0.0);
    }

    /// The v1.6.3 pin-high class, guarded directly: a departed consumer must
    /// not leave background capture running for the rest of the session. That
    /// bug shipped once already because a per-peer max was never cleared on
    /// teardown, and only a KSP restart recovered it.
    #[tokio::test]
    async fn a_departed_consumer_cannot_pin_background_on() {
        let dir = tempfile::tempdir().expect("tempdir");
        let reg = CameraRegistry::new(dir.path().to_path_buf());

        reg.set_background_request(1, 2.0).await;
        reg.set_background_request(2, 5.0).await;
        assert_eq!(reg.requested_background_fps().await, 5.0);

        assert!(reg.forget_background_request(2).await, "the loud peer left");
        assert_eq!(
            reg.requested_background_fps().await,
            2.0,
            "max relaxes to the remaining consumer, not stuck at 5"
        );

        assert!(reg.forget_background_request(1).await);
        assert_eq!(
            reg.requested_background_fps().await,
            0.0,
            "last consumer gone -> background capture fully off"
        );
        assert!(
            !reg.forget_background_request(1).await,
            "forgetting is idempotent, so a double teardown is harmless"
        );
    }

    /// A manual SetRenderSize acts as a CAP: effective = min(auto_max, manual).
    #[tokio::test]
    async fn manual_render_cap_bounds_the_auto_max() {
        let (_dir, cam) = attach_camera_for_tracker(7_003).await;
        cam.record_display_size(1, 512, 512).await;
        cam.set_manual_render_cap(Some((256, 256))).await;
        assert_eq!(cam.effective_render_size().await, Some((256, 256)));

        // Clearing the cap frees it back to the auto max.
        cam.set_manual_render_cap(None).await;
        assert_eq!(cam.effective_render_size().await, Some((512, 512)));
    }

    /// A forced feed sizes to the ring ceiling regardless of demand: even the
    /// only reported display size being tiny doesn't shrink it back down.
    #[tokio::test]
    async fn forced_full_res_sizes_to_the_ceiling_over_tiny_demand() {
        let (_dir, cam) = attach_camera_for_tracker(7_005).await;
        cam.record_display_size(1, 200, 200).await;
        assert_eq!(cam.effective_render_size().await, Some((208, 208)));

        cam.set_forced(1, true).await;
        assert_eq!(
            cam.effective_render_size().await,
            Some((1024, 1024)),
            "forcing must size to the ring ceiling, not the tiny display demand"
        );
    }

    /// Force is OR-aggregated across peers: still forced while ANY peer holds
    /// it, released only once the last one clears (mirrors the display-size
    /// MAX-across-consumers relax-on-departure shape, but with an OR instead
    /// of a MAX).
    #[tokio::test]
    async fn forced_full_res_or_aggregates_across_peers() {
        let (_dir, cam) = attach_camera_for_tracker(7_006).await;
        cam.record_display_size(1, 200, 200).await;

        cam.set_forced(1, true).await;
        cam.set_forced(2, true).await;
        assert_eq!(cam.effective_render_size().await, Some((1024, 1024)));

        cam.set_forced(1, false).await;
        assert_eq!(
            cam.effective_render_size().await,
            Some((1024, 1024)),
            "still forced while peer 2 holds it"
        );

        cam.set_forced(2, false).await;
        assert_eq!(
            cam.effective_render_size().await,
            Some((208, 208)),
            "released back to demand once every peer clears"
        );
    }

    /// `registry.forget_forced(flight_id, peer_id)` mirrors
    /// `registry.forget_display_size(flight_id, peer_id)`: the single-camera
    /// clear used on an explicit Unsubscribe. Regression coverage for the
    /// leak where `handle_unsubscribe` cleared the display-size report but
    /// never the force pin, so a feed a peer had forced to the ring ceiling
    /// stayed pinned there forever once that peer unsubscribed without a
    /// full Disconnect (e.g. switching feeds mid-recording).
    #[tokio::test]
    async fn forget_forced_relaxes_the_ceiling_for_one_camera_on_unsubscribe() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 1024,
            max_height: 1024,
        };
        for id in [7_301u32, 7_302u32] {
            MmapFrameRing::create(&shm.join(format!("{id}.ring")), cfg).expect("create ring");
        }
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let cam_a = registry.get(7_301).await.expect("cam a");
        let cam_b = registry.get(7_302).await.expect("cam b");

        cam_a.set_forced(1, true).await;
        cam_b.set_forced(1, true).await;
        assert_eq!(cam_a.effective_render_size().await, Some((1024, 1024)));
        assert_eq!(cam_b.effective_render_size().await, Some((1024, 1024)));

        registry.forget_forced(7_301, 1).await;

        assert_eq!(
            cam_a.effective_render_size().await,
            None,
            "unsubscribing from camera A must release peer 1's force on A"
        );
        assert_eq!(
            cam_b.effective_render_size().await,
            Some((1024, 1024)),
            "camera B is untouched -- the clear is single-camera scoped, not peer-wide"
        );
    }

    /// `forget_forced_all(peer_id)` sweeps every camera, mirroring
    /// `forget_display_size_all`: a peer disconnecting must not leave a
    /// force pinned on a camera it forgot to explicitly release.
    #[tokio::test]
    async fn forget_forced_all_sweeps_every_camera_for_the_peer() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 1024,
            max_height: 1024,
        };
        for id in [7_201u32, 7_202u32] {
            MmapFrameRing::create(&shm.join(format!("{id}.ring")), cfg).expect("create ring");
        }
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let cam_a = registry.get(7_201).await.expect("cam a");
        let cam_b = registry.get(7_202).await.expect("cam b");

        cam_a.set_forced(1, true).await;
        cam_b.set_forced(1, true).await;
        assert_eq!(cam_a.effective_render_size().await, Some((1024, 1024)));
        assert_eq!(cam_b.effective_render_size().await, Some((1024, 1024)));

        registry.forget_forced_all(1).await;
        assert_eq!(
            cam_a.effective_render_size().await,
            None,
            "peer sweep must clear the force on every camera it touched"
        );
        assert_eq!(cam_b.effective_render_size().await, None);
    }

    /// Regression: an unforced feed's effective size is unaffected by the
    /// force branch existing at all.
    #[tokio::test]
    async fn unforced_feed_is_unchanged() {
        let (_dir, cam) = attach_camera_for_tracker(7_007).await;
        assert_eq!(cam.effective_render_size().await, None);

        cam.record_display_size(1, 512, 512).await;
        assert_eq!(cam.effective_render_size().await, Some((512, 512)));

        cam.set_manual_render_cap(Some((256, 256))).await;
        assert_eq!(cam.effective_render_size().await, Some((256, 256)));
    }

    /// A kerbal-camera manifest (`kind:"kerbal"`, a persistent id, a crew
    /// location) threads through `rescan` into both the internal
    /// `CameraState` and the `GET /cameras` `CameraInfo` shape.
    #[tokio::test]
    async fn rescan_populates_kerbal_camera_kind_from_manifest() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 9_010;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("create ring");

        let content = format!(
            r#"{{"flight_id":{flight_id},"kind":"kerbal","kerbal_persistent_id":42,"crew_location":"seat","part_name":"","part_title":"","camera_name":"Jeb's Face","vessel_name":"Kerbal X","supports_zoom":false,"fov":60.0,"fov_min":60.0,"fov_max":60.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
        );
        tokio::fs::write(shm.join(format!("{flight_id}.info.json")), content)
            .await
            .unwrap();

        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;

        let cam = registry.get(flight_id).await.expect("camera attached");
        assert_eq!(cam.kind, CameraKind::Kerbal);
        assert_eq!(cam.kerbal_persistent_id, Some(42));
        assert_eq!(cam.crew_location(), Some(CrewLocation::Seat));

        let info = registry
            .list()
            .await
            .into_iter()
            .find(|c| c.flight_id == flight_id)
            .expect("camera in list");
        assert_eq!(info.kind, CameraKind::Kerbal);
        assert_eq!(info.kerbal_persistent_id, Some(42));
        assert_eq!(info.crew_location, Some(CrewLocation::Seat));
        let json = serde_json::to_value(&info).unwrap();
        assert!(
            json.get("commandCentre").is_none(),
            "non-command cameras omit commandCentre so existing payloads are unchanged"
        );
    }

    /// A command camera manifest threads its kind and station
    /// identity through `rescan` into `/cameras`, and the camera carries the
    /// same per-camera stats fields as any other kind (it rides the normal
    /// ring/registry path).
    #[tokio::test]
    async fn rescan_populates_command_centre_camera_from_manifest() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 0x8123_4567;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("create ring");

        let content = format!(
            r#"{{"lifecycle":"active","kind":"command","flight_id":{flight_id},"part_name":"kerbcast.commandCamera","part_title":"Command camera","camera_name":"KSC tracking","vessel_name":"KSC","supports_zoom":false,"fov":30,"fov_min":30,"fov_max":30,"supports_pan":false,"pan_yaw_min":0,"pan_yaw_max":0,"pan_pitch_min":0,"pan_pitch_max":0,"station_id":"ground:KSC","station_node_name":"KSC","station_name":"Kerbal Space Center","station_body":"Kerbin","station_latitude":-0.13,"station_longitude":-74.6,"station_altitude":95.5}}"#,
        );
        tokio::fs::write(shm.join(format!("{flight_id}.info.json")), content)
            .await
            .unwrap();

        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;

        let cam = registry.get(flight_id).await.expect("camera attached");
        assert_eq!(cam.kind, CameraKind::Command);
        let station = cam.command_centre.clone().expect("station identity");
        assert_eq!(station.station_id, "ground:KSC");
        assert_eq!(station.node_name, "KSC");
        assert_eq!(station.body, "Kerbin");
        assert!((station.altitude - 95.5).abs() < 1e-9);

        let info = registry
            .list()
            .await
            .into_iter()
            .find(|c| c.flight_id == flight_id)
            .expect("camera in list");
        assert_eq!(info.kind, CameraKind::Command);
        let json = serde_json::to_value(&info).unwrap();
        assert_eq!(json["kind"], "command");
        assert_eq!(json["commandCentre"]["stationId"], "ground:KSC");
        assert_eq!(json["commandCentre"]["displayName"], "Kerbal Space Center");
        assert_eq!(json["commandCentre"]["subjectPersistentId"], 0);
        assert!(json["commandCentre"].get("aimKind").is_none());
        assert_eq!(json["commandCentre"]["targets"], serde_json::json!([]));
        for key in [
            "targetCaptureFps",
            "displayed",
            "captureFps",
            "sentFps",
            "keyframesSent",
            "keyframeRequestsReceived",
        ] {
            assert!(json.get(key).is_some(), "command camera reports {key}");
        }
    }

    /// A created command camera carries its creator's token, can be
    /// destroyed and aimed through `global.commands.json`; the settings
    /// camera can only be aimed.
    #[tokio::test]
    async fn created_command_cameras_and_the_request_file() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        let created_id: u32 = 0x8000_0101;
        let settings_id: u32 = 0x8000_0202;
        for (id, extra) in [
            (
                created_id,
                r#","command_created":true,"command_token":"tok-7""#,
            ),
            (settings_id, ""),
        ] {
            MmapFrameRing::create(&shm.join(format!("{id}.ring")), cfg).expect("create ring");
            let content = format!(
                r#"{{"lifecycle":"active","kind":"command","flight_id":{id},"camera_name":"Launchpad camera","station_id":"ground:LaunchPad","station_node_name":"LaunchPad","station_name":"Launch Pad"{extra}}}"#
            );
            tokio::fs::write(shm.join(format!("{id}.info.json")), content)
                .await
                .unwrap();
        }
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;

        let list = registry.list().await;
        let json = |id: u32| {
            serde_json::to_value(list.iter().find(|c| c.flight_id == id).unwrap()).unwrap()
        };
        assert_eq!(json(created_id)["commandCentre"]["created"], true);
        assert_eq!(json(created_id)["commandCentre"]["token"], "tok-7");
        assert_eq!(json(settings_id)["commandCentre"]["created"], false);
        assert!(json(settings_id)["commandCentre"].get("token").is_none());

        assert!(registry
            .request_destroy_command_camera(settings_id)
            .await
            .is_err());
        assert!(registry
            .request_destroy_command_camera(12345)
            .await
            .is_err());
        let first = registry
            .request_destroy_command_camera(created_id)
            .await
            .expect("created camera can be destroyed");
        let look = registry
            .request_command_aim(SetCommandAimPayload {
                flight_id: settings_id,
                aim: None,
            })
            .await
            .expect("any command camera takes an aim");
        assert_eq!(look, first + 1, "ids only grow");

        let file: crate::commands::CommandFile =
            serde_json::from_slice(&tokio::fs::read(shm.join(COMMANDS_FILE)).await.unwrap())
                .unwrap();
        assert_eq!(file.requests.len(), 2);
        assert_eq!(
            file.requests[0].op,
            CommandOp::Destroy(DestroyCommandCameraPayload {
                flight_id: created_id
            })
        );

        /* A second registry (a restarted sidecar) carries the ids on. */
        let restarted = CameraRegistry::new(shm.to_path_buf());
        restarted.rescan().await;
        let next = restarted
            .request_destroy_command_camera(created_id)
            .await
            .unwrap();
        assert_eq!(next, look + 1);

        /* Every write bumped the signal, across the restart too. */
        let signal = ChangeSignal::open(&shm.join(COMMANDS_SIGNAL_FILE)).unwrap();
        assert_eq!(signal.count(), 3);
    }

    /// While the plugin reports a command authority, browser aims are refused
    /// with a code and never reach the request file.
    #[tokio::test]
    async fn aims_are_refused_while_the_lock_is_held() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let id: u32 = 0x8000_0303;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{id}.ring")), cfg).expect("create ring");
        tokio::fs::write(
            shm.join(format!("{id}.info.json")),
            format!(
                r#"{{"lifecycle":"active","kind":"command","flight_id":{id},"camera_name":"Launchpad camera","station_id":"ground:LaunchPad","station_node_name":"LaunchPad"}}"#
            ),
        )
        .await
        .unwrap();
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let write = |track: &str| {
            std::fs::write(
                shm.join("global.status.json"),
                format!(
                    r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[{{"flightId":{id},"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandTrack":{track}}}]}}"#
                ),
            )
            .unwrap();
        };
        let aim = || SetCommandAimPayload {
            flight_id: id,
            aim: None,
        };

        write(COMMAND_TRACK_JSON);
        registry.poll_status().await;
        let (message, code) = registry.request_command_aim(aim()).await.unwrap_err();
        assert_eq!(code, Some(ErrorCode::CommandLocked));
        assert!(message.contains("mission-control"), "{message}");
        assert!(!shm.join(COMMANDS_FILE).exists());

        /* A search of a region is still an aim: the holder's lock refuses it as well. */
        let search = || SetCommandAimPayload {
            flight_id: id,
            aim: Some(
                serde_json::from_str(r#"{"kind":"vessel","persistentId":7,"allowUncertain":true}"#)
                    .unwrap(),
            ),
        };
        let (_, code) = registry.request_command_aim(search()).await.unwrap_err();
        assert_eq!(code, Some(ErrorCode::CommandLocked));
        assert!(!shm.join(COMMANDS_FILE).exists());

        write(&COMMAND_TRACK_JSON.replace(r#""authority":{"owner":"mission-control"},"#, ""));
        registry.poll_status().await;
        assert!(registry.request_command_aim(aim()).await.is_ok());
        assert!(registry.request_command_aim(search()).await.is_ok());
        let written = std::fs::read_to_string(shm.join(COMMANDS_FILE)).unwrap();
        assert!(written.contains(r#""allowUncertain":true"#), "{written}");
    }

    /// An aim at a craft missing from the camera's latest target list (one
    /// merged away in a dock, say) is refused with a code; with no list yet,
    /// or an empty one, the plugin decides.
    #[tokio::test]
    async fn aims_at_craft_outside_the_target_list_are_refused() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let id: u32 = 0x8000_0304;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{id}.ring")), cfg).expect("create ring");
        tokio::fs::write(
            shm.join(format!("{id}.info.json")),
            format!(
                r#"{{"lifecycle":"active","kind":"command","flight_id":{id},"camera_name":"Launchpad camera","station_id":"ground:LaunchPad","station_node_name":"LaunchPad"}}"#
            ),
        )
        .await
        .unwrap();
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let write = |centre: &str| {
            std::fs::write(
                shm.join("global.status.json"),
                format!(
                    r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[{{"flightId":{id},"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{centre}}}]}}"#
                ),
            )
            .unwrap();
        };
        let vessel = |pid: u32| SetCommandAimPayload {
            flight_id: id,
            aim: Some(CommandAim {
                kind: CommandAimKind::Vessel,
                persistent_id: Some(pid),
                ..serde_json::from_str(r#"{"kind":"vessel"}"#).unwrap()
            }),
        };
        let orbit_of = |pid: Option<u32>| {
            SetCommandAimPayload {
            flight_id: id,
            aim: Some(CommandAim {
                subject_persistent_id: pid,
                ..serde_json::from_str(
                    r#"{"kind":"orbit","body":"Kerbin","inclination":0,"eccentricity":0,"semiMajorAxis":700000,"lan":0,"argumentOfPeriapsis":0,"meanAnomalyAtEpoch":0,"epoch":0}"#,
                )
                .unwrap()
            }),
        }
        };

        /* No status yet: the plugin decides. */
        assert!(registry.request_command_aim(vessel(99)).await.is_ok());

        write(COMMAND_CENTRE_JSON);
        registry.poll_status().await;
        let (message, code) = registry.request_command_aim(vessel(99)).await.unwrap_err();
        assert_eq!(code, Some(ErrorCode::CommandTargetUnknown));
        assert!(message.contains("99"), "{message}");
        let (_, code) = registry
            .request_command_aim(orbit_of(Some(99)))
            .await
            .unwrap_err();
        assert_eq!(code, Some(ErrorCode::CommandTargetUnknown));

        /* Listed craft, whatever their eligibility, and subjectless aims pass. */
        assert!(registry.request_command_aim(vessel(42)).await.is_ok());
        assert!(registry.request_command_aim(vessel(7)).await.is_ok());
        assert!(registry
            .request_command_aim(orbit_of(Some(7)))
            .await
            .is_ok());
        assert!(registry.request_command_aim(orbit_of(None)).await.is_ok());
        assert!(registry
            .request_command_aim(SetCommandAimPayload {
                flight_id: id,
                aim: None
            })
            .await
            .is_ok());

        write(r#"{"subjectPersistentId":0,"trackingLevel":1,"targets":[]}"#);
        registry.poll_status().await;
        assert!(registry.request_command_aim(vessel(99)).await.is_ok());
    }

    /// A station with no display name reads as its node name.
    #[test]
    fn command_centre_display_name_falls_back_to_node_name() {
        let m: InfoManifest = serde_json::from_str(
            r#"{"flight_id":1,"kind":"command","station_id":"ground:KSC","station_node_name":"KSC","station_name":""}"#,
        )
        .unwrap();
        assert_eq!(
            command_centre_from_manifest(&m).unwrap().display_name,
            "KSC"
        );
    }

    const COMMAND_CENTRE_JSON: &str = r#"{"aimKind":"vessel","subjectPersistentId":42,"rangeM":12300.0,"trackingLevel":2,"targets":[{"persistentId":42,"vesselName":"Kerbal X","vesselType":"Ship","rangeM":12300.0,"eligibility":"ok","eligibilityText":"Trackable"},{"persistentId":7,"vesselName":"Ast. HSJ-227","vesselType":"SpaceObject","eligibility":"levelTooLow","eligibilityText":"Upgrade the Tracking Station"}]}"#;

    /// Under a held lock the plugin sends only the UT, the lock's owner and
    /// the events; the rest takes its defaults rather than dropping the track.
    #[test]
    fn a_locked_command_track_parses_with_the_rest_defaulted() {
        let track = per_camera_with(Some(
            r#"{"ut":10.5,"authority":{"owner":"mission"},"events":[{"ut":10.0,"occluded":true,"occluder":"Mun","sunlit":false,"blank":null}]}"#,
        ))
        .command_track
        .expect("command track");
        assert_eq!(track.ut, 10.5);
        assert!(!track.has_fix && track.range_m.is_none() && track.bracket_half_px.is_none());
        assert!(track.framing_fits && track.true_offset_px.is_none() && track.blank.is_none());
        assert_eq!(track.events.len(), 1);
        assert_eq!(track.authority.map(|a| a.owner).as_deref(), Some("mission"));
    }

    /// Each write stamps the targets list with its UT; that alone is no
    /// change, so viewers keep the UT the content first had.
    #[test]
    fn command_centre_ut_alone_is_no_change_and_merges_through() {
        let parse = |ut: f64, range: f64| -> Option<CommandTargetsStatus> {
            Some(
                serde_json::from_str(&format!(
                    r#"{{"ut":{ut},"subjectPersistentId":42,"rangeM":{range},"trackingLevel":2,"targets":[]}}"#
                ))
                .unwrap(),
            )
        };
        assert!(!command_targets_changed(
            &parse(10.0, 100.0),
            &parse(11.0, 100.0)
        ));
        assert!(command_targets_changed(
            &parse(10.0, 100.0),
            &parse(11.0, 200.0)
        ));
        assert!(
            command_targets_changed(&parse(10.0, 100.0), &parse(5.0, 100.0)),
            "a revert's earlier UT is a change, so the list shows from the UT the game is at"
        );
        let m: InfoManifest = serde_json::from_str(
            r#"{"flight_id":7,"kind":"command","station_id":"ground:KSC","station_node_name":"KSC","station_name":"Kerbal Space Center"}"#,
        )
        .unwrap();
        let merged = command_centre_with(
            &command_centre_from_manifest(&m),
            parse(10.0, 100.0).as_ref(),
        )
        .expect("merged");
        assert_eq!(merged.ut, Some(10.0));
    }

    #[test]
    fn command_centre_status_parses_and_merges_over_the_manifest() {
        let per: PerCameraStatus = serde_json::from_str(&format!(
            r#"{{"flightId":7,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{COMMAND_CENTRE_JSON}}}"#
        ))
        .unwrap();
        let status = per.command_targets.expect("command targets status");
        assert_eq!(status.targets.len(), 2);
        assert_eq!(
            status.targets[1].eligibility,
            crate::protocol::CommandTargetEligibility::LevelTooLow
        );
        assert!(status.targets[1].range_m.is_none());

        let m: InfoManifest = serde_json::from_str(
            r#"{"flight_id":7,"kind":"command","station_id":"ground:KSC","station_node_name":"KSC","station_name":"Kerbal Space Center"}"#,
        )
        .unwrap();
        let merged =
            command_centre_with(&command_centre_from_manifest(&m), Some(&status)).expect("merged");
        assert_eq!(merged.station_id, "ground:KSC");
        assert_eq!(merged.subject_persistent_id, 42);
        assert_eq!(merged.aim_kind, Some(CommandAimKind::Vessel));
        assert_eq!(merged.range_m, Some(12300.0));
        assert_eq!(merged.tracking_level, 2);
        assert_eq!(merged.targets, status.targets);
        assert!(command_centre_with(&None, Some(&status)).is_none());

        let malformed: PerCameraStatus = serde_json::from_str(
            r#"{"flightId":7,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{"targets":"nope"}}"#,
        )
        .unwrap();
        assert!(malformed.command_targets.is_none(), "malformed is dropped");
    }

    /// A world model's eligibility codes parse, and one this sidecar does not
    /// know reads as unknown rather than dropping the whole target list.
    #[test]
    fn unknown_eligibility_keeps_the_rest_of_the_targets() {
        let per: PerCameraStatus = serde_json::from_str(
            r#"{"flightId":7,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{"subjectPersistentId":42,"targets":[{"persistentId":42,"vesselName":"A","vesselType":"Ship","eligibility":"tooUncertain","eligibilityText":"Position too uncertain"},{"persistentId":43,"vesselName":"B","vesselType":"Ship","eligibility":"fromTheFuture","eligibilityText":"?"},{"persistentId":44,"vesselName":"C","vesselType":"Probe","eligibility":"stale","eligibilityText":"Out of date"}]}}"#,
        )
        .unwrap();
        let status = per.command_targets.expect("the list survives");
        use crate::protocol::CommandTargetEligibility as E;
        let codes: Vec<_> = status.targets.iter().map(|t| t.eligibility).collect();
        assert_eq!(codes, vec![E::TooUncertain, E::Unknown, E::Stale]);
    }

    /// A 1.12 manifest names its site by key, kind and vantage craft, the
    /// status keeps the vantage current, and the deprecated station id is
    /// still derived for older clients.
    #[test]
    fn command_site_key_kind_and_vantage_reach_the_camera() {
        let m: InfoManifest = serde_json::from_str(
            r#"{"flight_id":9,"kind":"command","site_key":"vessel:41","site_kind":"vessel","vantage_persistent_id":41,"station_id":"ground:vessel:41","station_node_name":"vessel:41","station_name":"Relay camera"}"#,
        )
        .unwrap();
        let before_status = command_centre_from_manifest(&m).expect("identity");
        assert_eq!(
            before_status.vantage_persistent_id, 41,
            "the manifest's vantage shows before the first status write"
        );
        let per: PerCameraStatus = serde_json::from_str(
            r#"{"flightId":9,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{"subjectPersistentId":0,"trackingLevel":3,"targets":[],"vantagePersistentId":77}}"#,
        )
        .unwrap();
        let merged = command_centre_with(&Some(before_status), per.command_targets.as_ref())
            .expect("merged");
        assert_eq!(merged.site_key, "vessel:41");
        assert_eq!(merged.site_kind, SiteKind::Vessel);
        assert_eq!(merged.vantage_persistent_id, 77);
        assert_eq!(merged.station_id, "ground:vessel:41");

        let json = serde_json::to_value(&merged).unwrap();
        assert_eq!(json["siteKey"], "vessel:41");
        assert_eq!(json["siteKind"], "vessel");
        assert_eq!(json["vantagePersistentId"], 77);

        let old: InfoManifest = serde_json::from_str(
            r#"{"flight_id":1,"kind":"command","station_id":"ground:KSC","station_node_name":"KSC"}"#,
        )
        .unwrap();
        let old = command_centre_from_manifest(&old).unwrap();
        assert_eq!(
            (old.site_key.as_str(), old.site_kind),
            ("KSC", SiteKind::Station)
        );
        for (node, kind) in [
            ("vessel:12", SiteKind::Vessel),
            ("surface:Mun:1.00000:2.00000", SiteKind::Surface),
        ] {
            let m: InfoManifest = serde_json::from_str(&format!(
                r#"{{"flight_id":1,"kind":"command","station_id":"ground:{node}","station_node_name":"{node}"}}"#
            ))
            .unwrap();
            assert_eq!(
                command_centre_from_manifest(&m).unwrap().site_kind,
                kind,
                "a 1.11 manifest's kind comes from its key"
            );
        }
    }

    /// A camera network camera's status names where it stands now, which
    /// the camera list shows over the site it was built at, so a cut
    /// relabels it; a malformed network part is dropped alone.
    #[test]
    fn a_network_cut_relabels_the_camera_list() {
        let m: InfoManifest = serde_json::from_str(
            r#"{"flight_id":9,"kind":"command","site_key":"KSC","site_kind":"station","station_id":"ground:KSC","station_node_name":"KSC","station_name":"Kerbal Space Center","command_created":true}"#,
        )
        .unwrap();
        let built = command_centre_from_manifest(&m);
        let status = |site: &str, label: &str| -> Option<CommandTargetsStatus> {
            let per: PerCameraStatus = serde_json::from_str(&format!(
                r#"{{"flightId":9,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{{"subjectPersistentId":42,"trackingLevel":3,"targets":[],"site":{{"siteKey":"{site}","siteKind":"station","displayName":"{label}","body":"Kerbin","latitude":-6.5,"longitude":-141.6,"altitude":3000.0}},"network":{{"name":"Ground net","followsActiveVessel":true,"state":"ok","vantages":[{{"siteKey":"KSC","label":"Kerbal Space Center","state":"belowHorizon","active":false,"fallback":false}},{{"siteKey":"{site}","label":"{label}","state":"ok","active":true,"fallback":true}}]}}}}}}"#
            ))
            .unwrap();
            per.command_targets
        };
        let at_rim = status("Crater Rim", "North dish");
        let merged = command_centre_with(&built, at_rim.as_ref()).expect("merged");
        assert_eq!(merged.site_key, "Crater Rim");
        assert_eq!(merged.node_name, "Crater Rim");
        assert_eq!(merged.station_id, "ground:Crater Rim");
        assert_eq!(
            merged.display_name, "North dish",
            "the host's label names the camera's site"
        );
        assert_eq!((merged.latitude, merged.altitude), (-6.5, 3000.0));
        let network = merged.network.as_ref().expect("network");
        assert_eq!(network.name, "Ground net");
        assert_eq!(network.follows_active_vessel, Some(true));
        assert_eq!(network.state, "ok");
        assert_eq!(network.vantages.len(), 2);
        assert!(network.vantages[1].active && network.vantages[1].fallback);
        assert_eq!(network.vantages[0].state, "belowHorizon");

        let json = serde_json::to_value(&merged).unwrap();
        assert_eq!(json["network"]["vantages"][1]["siteKey"], "Crater Rim");
        assert_eq!(json["network"]["followsActiveVessel"], true);
        assert_eq!(json["displayName"], "North dish");

        assert!(
            command_targets_changed(&at_rim, &status("Nye Island", "Nye Island")),
            "a cut is a change viewers hear about"
        );

        let plain = command_centre_with(&built, None).expect("identity");
        assert!(
            plain.network.is_none() && plain.site_key == "KSC",
            "before any status, the manifest's site"
        );

        let per: PerCameraStatus = serde_json::from_str(
            r#"{"flightId":9,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"commandCentre":{"subjectPersistentId":42,"trackingLevel":3,"targets":[],"network":{"name":7},"site":"nope"}}"#,
        )
        .unwrap();
        let kept = per
            .command_targets
            .expect("the rest of the status survives");
        assert!(kept.network.is_none() && kept.site.is_none());
        assert_eq!(kept.subject_persistent_id, 42);
    }

    /// Station fields on a manifest of another kind are ignored.
    #[test]
    fn command_centre_identity_only_for_command_kind() {
        let m: InfoManifest =
            serde_json::from_str(r#"{"flight_id":1,"kind":"part","station_id":"ground:KSC"}"#)
                .unwrap();
        assert!(command_centre_from_manifest(&m).is_none());
        let g: InfoManifest = serde_json::from_str(r#"{"flight_id":1,"kind":"command"}"#).unwrap();
        assert!(
            command_centre_from_manifest(&g).is_none(),
            "no station id, no identity"
        );
    }

    /// A kerbal camera's `crew_location` updates LIVE when the plugin
    /// rewrites the manifest across the seat<->EVA switch. The feed reuses
    /// one ring (no destroyed tombstone, unchanged ring identity), so a
    /// fresh attach never fires; `rescan` must re-read the manifest for the
    /// live camera, update the existing `CameraState` in place, mark it
    /// dirty so subscribers relabel, and surface the new value in
    /// `/cameras`.
    #[tokio::test]
    async fn rescan_updates_kerbal_crew_location_live_across_eva_switch() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 9_012;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("create ring");

        let manifest = |loc: &str| {
            format!(
                r#"{{"flight_id":{flight_id},"kind":"kerbal","kerbal_persistent_id":42,"crew_location":"{loc}","part_name":"","part_title":"","camera_name":"Jeb's Face","vessel_name":"Kerbal X","supports_zoom":false,"fov":0.0,"fov_min":0.0,"fov_max":0.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
            )
        };
        let info_path = shm.join(format!("{flight_id}.info.json"));
        tokio::fs::write(&info_path, manifest("seat"))
            .await
            .unwrap();

        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        // Hold a handle to the live camera; interior mutability means this
        // same Arc must observe the update below.
        let cam = registry.get(flight_id).await.expect("camera attached");
        assert_eq!(cam.crew_location(), Some(CrewLocation::Seat));
        // Drain any attach-driven dirty state so we can isolate the relabel.
        let _ = registry.take_dirty_cameras().await;

        // Plugin flips the SAME manifest to EVA (same ring, no tombstone).
        tokio::fs::write(&info_path, manifest("eva")).await.unwrap();
        registry.rescan().await;

        // Live CameraState reflects the flip in place...
        assert_eq!(cam.crew_location(), Some(CrewLocation::Eva));
        // ...the `/cameras` shape carries it...
        let info = registry
            .list()
            .await
            .into_iter()
            .find(|c| c.flight_id == flight_id)
            .expect("camera in list");
        assert_eq!(info.crew_location, Some(CrewLocation::Eva));
        // ...and the camera is marked dirty so subscribers relabel live.
        assert!(registry.take_dirty_cameras().await.contains(&flight_id));
    }

    #[tokio::test]
    async fn rescan_relabels_a_renamed_command_camera_on_the_same_attach() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 0xFFFF_0000;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("create ring");
        let info_path = shm.join(format!("{flight_id}.info.json"));
        let manifest = |name: &str| {
            format!(
                r#"{{"lifecycle":"active","kind":"command","flight_id":{flight_id},"camera_name":"{name}","vessel_name":"{name}"}}"#,
            )
        };
        tokio::fs::write(&info_path, manifest("Polar net"))
            .await
            .unwrap();

        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let cam = registry.get(flight_id).await.expect("camera attached");
        let _ = registry.take_dirty_cameras().await;

        tokio::fs::write(&info_path, manifest("Renamed"))
            .await
            .unwrap();
        let outcome = registry.rescan().await;

        assert!(outcome.attached.is_empty() && outcome.removed.is_empty());
        assert_eq!(cam.camera_name(), "Renamed");
        assert_eq!(cam.vessel_name(), "Renamed");
        assert!(registry.take_dirty_cameras().await.contains(&flight_id));

        /* A read caught mid-write parses as empty and changes nothing. */
        tokio::fs::write(&info_path, "{").await.unwrap();
        registry.rescan().await;
        assert_eq!(cam.camera_name(), "Renamed");
        assert!(registry.take_dirty_cameras().await.is_empty());
    }

    /// A partial/failed manifest read (no `crew_location` parsed) must NOT
    /// clobber a live kerbal camera's value. The plugin never writes null for
    /// a kerbal, so a parsed `None` means the re-read caught a mid-write; the
    /// last good value is kept and the camera is NOT marked dirty (no spurious
    /// blank relabel / flicker).
    #[tokio::test]
    async fn rescan_keeps_kerbal_crew_location_on_partial_manifest_read() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 9_013;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("create ring");
        let info_path = shm.join(format!("{flight_id}.info.json"));

        // Attach on EVA.
        let eva = format!(
            r#"{{"flight_id":{flight_id},"kind":"kerbal","kerbal_persistent_id":42,"crew_location":"eva","part_name":"","part_title":"","camera_name":"Jeb's Face","vessel_name":"Kerbal X","supports_zoom":false,"fov":0.0,"fov_min":0.0,"fov_max":0.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
        );
        tokio::fs::write(&info_path, eva).await.unwrap();
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let cam = registry.get(flight_id).await.expect("camera attached");
        assert_eq!(cam.crew_location(), Some(CrewLocation::Eva));
        let _ = registry.take_dirty_cameras().await;

        // A re-read that yields no crew_location (partial write / mid-rewrite):
        // valid JSON, field absent -> parses to None.
        let no_loc = format!(
            r#"{{"flight_id":{flight_id},"kind":"kerbal","kerbal_persistent_id":42,"part_name":"","part_title":"","camera_name":"Jeb's Face","vessel_name":"Kerbal X","supports_zoom":false,"fov":0.0,"fov_min":0.0,"fov_max":0.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
        );
        tokio::fs::write(&info_path, no_loc).await.unwrap();
        registry.rescan().await;

        // Value kept, not cleared; no spurious relabel.
        assert_eq!(cam.crew_location(), Some(CrewLocation::Eva));
        assert!(
            registry.take_dirty_cameras().await.is_empty(),
            "partial read must not mark the camera dirty",
        );
    }

    /// A part manifest with no `kind` field at all (every manifest written
    /// before this feature) defaults to `Part`/`None`/`None`: additive,
    /// existing cameras are unaffected.
    #[tokio::test]
    async fn rescan_defaults_to_part_camera_kind_when_manifest_omits_kind() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 9_011;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("create ring");

        let content = format!(
            r#"{{"flight_id":{flight_id},"part_name":"testPart","part_title":"Test Camera","camera_name":"Cam 1","vessel_name":"Kerbal X","supports_zoom":false,"fov":60.0,"fov_min":10.0,"fov_max":90.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
        );
        tokio::fs::write(shm.join(format!("{flight_id}.info.json")), content)
            .await
            .unwrap();

        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;

        let cam = registry.get(flight_id).await.expect("camera attached");
        assert_eq!(cam.kind, CameraKind::Part);
        assert_eq!(cam.kerbal_persistent_id, None);
        assert_eq!(cam.crew_location(), None);

        let info = registry
            .list()
            .await
            .into_iter()
            .find(|c| c.flight_id == flight_id)
            .expect("camera in list");
        assert_eq!(info.kind, CameraKind::Part);
        assert_eq!(info.kerbal_persistent_id, None);
        assert_eq!(info.crew_location, None);
    }

    /// `add_track` / `remove_track` drive the subscriber count that gates
    /// encoding — the efficiency premise of the dynamic slot model. The
    /// transitions the slot pool relies on: subscribe -> 1, a second slot on
    /// the same camera -> 2, unsubscribe one -> 1, last viewer -> 0; and
    /// removing a track the camera isn't feeding is a no-op.
    #[tokio::test]
    async fn subscriber_count_transitions() {
        use webrtc::api::media_engine::MIME_TYPE_H264;
        use webrtc::rtp_transceiver::rtp_codec::RTCRtpCodecCapability;

        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&dir.path().join("1.ring"), cfg).expect("create ring");
        let registry = CameraRegistry::new(dir.path().to_path_buf());
        registry.rescan().await;
        let cam = registry.get(1).await.expect("camera attached from ring");

        let mk = || {
            Arc::new(VideoTrack::new(
                RTCRtpCodecCapability {
                    mime_type: MIME_TYPE_H264.to_owned(),
                    ..Default::default()
                },
                "video".to_owned(),
                "stream".to_owned(),
                None,
            ))
        };
        let a = mk();
        let b = mk();

        assert_eq!(cam.add_track(a.clone()).await, 1, "first subscribe");
        assert_eq!(
            cam.add_track(b.clone()).await,
            2,
            "second slot, same camera"
        );
        assert_eq!(
            cam.add_track(b.clone()).await,
            2,
            "binding the same slot again is a no-op"
        );
        assert_eq!(cam.remove_track(&a).await, 1, "unsubscribe one slot");
        assert_eq!(cam.remove_track(&b).await, 0, "last viewer leaves");
        assert_eq!(
            cam.remove_track(&a).await,
            0,
            "removing an unbound track is a no-op"
        );
    }

    // KSP reuses part.flightID across revert/recover, so a camera can be torn
    // down (tombstoned as destroyed for the SIGNAL LOST UI) and then spawned
    // again under the SAME flight_id. The rescan must resurrect the tombstone
    // to active when a fresh ring reappears for it, or the camera is stuck
    // destroyed and unsubscribable forever (peer.rs rejects destroyed cameras).
    #[tokio::test]
    async fn destroyed_camera_resurrects_when_ring_reappears_for_reused_flight_id() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        let shm = dir.path();
        let id: u32 = 42;
        let write_manifest = |lifecycle: &str| {
            let content = format!(
                r#"{{"lifecycle":"{lifecycle}","flight_id":{id},"part_name":"hc.launchcam","part_title":"KSC Launchpad Camera","camera_name":"LaunchCam","vessel_name":"vmod test","supports_zoom":false,"fov":60.0,"fov_min":10.0,"fov_max":90.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
            );
            std::fs::write(shm.join(format!("{id}.info.json")), content).unwrap();
        };
        let ring_path = shm.join(format!("{id}.ring"));
        let registry = CameraRegistry::new(shm.to_path_buf());

        // 1. Fresh camera attaches active.
        MmapFrameRing::create(&ring_path, cfg).expect("create ring");
        write_manifest("active");
        registry.rescan().await;
        assert!(
            !registry
                .get(id)
                .await
                .expect("camera attached")
                .destroyed
                .load(Ordering::Acquire),
            "fresh camera is active"
        );

        // 2. Part destroyed: plugin writes lifecycle=destroyed then deletes ring.
        write_manifest("destroyed");
        std::fs::remove_file(&ring_path).unwrap();
        registry.rescan().await;
        assert!(
            registry
                .get(id)
                .await
                .expect("destroyed camera retained as tombstone")
                .destroyed
                .load(Ordering::Acquire),
            "tombstoned after part destroyed"
        );
        // The destruction notification has gone out to peers by now.
        registry.acknowledge_destruction(id).await;

        // 3. Revert reuses the same flight_id: fresh ring + active manifest.
        MmapFrameRing::create(&ring_path, cfg).expect("recreate ring");
        write_manifest("active");
        let outcome = registry.rescan().await;
        assert!(
            !registry
                .get(id)
                .await
                .expect("camera present after resurrect")
                .destroyed
                .load(Ordering::Acquire),
            "camera must resurrect to active when its ring reappears (flight_id reuse after revert)"
        );
        assert!(
            outcome.attached.contains(&id),
            "resurrection must be announced as an attach so peers rebind"
        );
    }

    // Reproduces the vessel-switch stale-feed bug (kerbcast#2): a camera
    // whose part persists across `onVesselChange` gets torn down and rebuilt
    // by RebuildCameraList without a destroyed tombstone (that path is
    // reserved for actual part destruction), deleting and recreating the
    // ring at the same flight_id within one frame. Before the ring_identity
    // check this was silently ignored by rescan (the entry wasn't flagged
    // destroyed) and the old mmap stayed pointed at the unlinked file
    // forever — no browser refresh could recover it.
    #[tokio::test]
    async fn live_camera_reattaches_when_ring_recreated_without_destroyed_tombstone() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        let shm = dir.path();
        let id: u32 = 7;
        let write_manifest = || {
            let content = format!(
                r#"{{"lifecycle":"active","flight_id":{id},"part_name":"hc.navcam","part_title":"NavCam","camera_name":"NavCam","vessel_name":"booster","supports_zoom":false,"fov":60.0,"fov_min":10.0,"fov_max":90.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
            );
            std::fs::write(shm.join(format!("{id}.info.json")), content).unwrap();
        };
        let ring_path = shm.join(format!("{id}.ring"));
        let registry = CameraRegistry::new(shm.to_path_buf());

        // 1. Fresh camera attaches active.
        MmapFrameRing::create(&ring_path, cfg).expect("create ring");
        write_manifest();
        registry.rescan().await;
        let first = registry.get(id).await.expect("camera attached");
        assert!(!first.destroyed.load(Ordering::Acquire));

        // 2. Vessel switch: plugin's normal (non-destroyed) teardown deletes
        // the ring and info.json with no tombstone, then RebuildCameraList
        // immediately recreates the same flight_id — all within one frame,
        // well before the sidecar's next ~1Hz rescan tick.
        std::fs::remove_file(&ring_path).unwrap();
        std::fs::remove_file(shm.join(format!("{id}.info.json"))).unwrap();
        MmapFrameRing::create(&ring_path, cfg).expect("recreate ring");
        write_manifest();

        let outcome = registry.rescan().await;
        assert!(
            outcome.attached.contains(&id),
            "reattach must be announced so peers rebind and stop reading the stale mmap"
        );
        let second = registry.get(id).await.expect("camera still present");
        assert!(
            !std::sync::Arc::ptr_eq(&first, &second),
            "the registry entry must be replaced, not left pointing at the unlinked ring"
        );
    }

    /// The viewers of a camera reattached in place are still connected and do
    /// not report again, so what they asked of it carries over to the new
    /// entry, and leaves with them as before.
    #[tokio::test]
    async fn an_in_place_reattach_keeps_what_viewers_asked_of_the_camera() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        let shm = dir.path();
        let ring_path = shm.join("7.ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        MmapFrameRing::create(&ring_path, cfg).expect("create ring");
        registry.rescan().await;
        let first = registry.get(7).await.expect("camera attached");
        registry.record_display_size(7, 3, 640, 360).await;
        registry.set_forced_full_res(7, 4, true).await;
        registry.set_size_hold(7, 5, true).await;
        registry
            .set_manual_render_size(7, Some((320, 180)))
            .await
            .unwrap();

        std::fs::remove_file(&ring_path).unwrap();
        MmapFrameRing::create(&ring_path, cfg).expect("recreate ring");
        registry.rescan().await;
        let second = registry.get(7).await.expect("camera still present");
        assert!(!std::sync::Arc::ptr_eq(&first, &second));
        assert_eq!(
            second
                .display_sizes
                .lock()
                .await
                .get(&3)
                .map(|&(w, h, _)| (w, h)),
            Some((640, 360))
        );
        assert!(second.forced_or_held_by(4).await, "the force");
        assert!(second.forced_or_held_by(5).await, "the hold");
        assert_eq!(*second.manual_render_cap.lock().await, Some((320, 180)));

        registry.forget_display_size_all(3).await;
        registry.forget_forced_all(4).await;
        assert!(second.display_sizes.lock().await.is_empty());
        assert!(!second.forced_or_held_by(4).await);
    }

    /// An in-place reattach is invisible in the camera list, so the attach
    /// number is what tells a client its stream started over. The rescan
    /// reports it as attached, which pushes every peer a snapshot built from
    /// `protocol_state`, and that carries the new number. So do the status
    /// delta and the destroyed state, since a 0 from either would leave a
    /// client with no baseline for the next change. Rescans that find the same
    /// ring keep it.
    #[tokio::test]
    async fn an_in_place_reattach_bumps_the_attach_number_and_is_announced() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        let shm = dir.path();
        let ring_path = shm.join("7.ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        MmapFrameRing::create(&ring_path, cfg).expect("create ring");
        registry.rescan().await;
        assert_eq!(registry.protocol_state(7).await.unwrap().attach, 1);

        let quiet = registry.rescan().await;
        assert!(quiet.attached.is_empty() && quiet.removed.is_empty());
        assert_eq!(
            registry.protocol_state(7).await.unwrap().attach,
            1,
            "same ring, same attach"
        );

        std::fs::remove_file(&ring_path).unwrap();
        MmapFrameRing::create(&ring_path, cfg).expect("recreate ring");
        let outcome = registry.rescan().await;
        assert_eq!(outcome.attached, vec![7]);
        assert!(outcome.removed.is_empty(), "the camera never left the list");
        assert_eq!(registry.protocol_state(7).await.unwrap().attach, 2);

        std::fs::write(
            shm.join("global.status.json"),
            r#"{"kspFps":60.0,"shedLevel":0,"cameras":[{"flightId":7,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64}]}"#,
        )
        .unwrap();
        let delta = registry.poll_status().await;
        assert_eq!(delta.changed_cameras.len(), 1);
        assert_eq!(delta.changed_cameras[0].attach, 2, "the status delta");
        assert_eq!(
            registry.destroyed_state(7).await.unwrap().attach,
            2,
            "the destroyed state"
        );
    }

    /// A camera that leaves and returns, or comes back from destroyed, gets an
    /// attach number it never had, so a client that saw the old one cannot
    /// mistake the new stream for it.
    #[tokio::test]
    async fn the_attach_number_keeps_rising_across_a_gap() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        let shm = dir.path();
        let ring_path = shm.join("7.ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        MmapFrameRing::create(&ring_path, cfg).expect("create ring");
        registry.rescan().await;
        std::fs::remove_file(&ring_path).unwrap();
        registry.rescan().await;
        assert!(registry.get(7).await.is_none());
        MmapFrameRing::create(&ring_path, cfg).expect("recreate ring");
        registry.rescan().await;
        assert_eq!(registry.get(7).await.expect("camera back").attach, 2);
    }

    /// A camera that was gone and comes back is a new camera: nothing carries.
    #[tokio::test]
    async fn a_camera_back_after_a_gap_starts_with_no_viewer_state() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        let shm = dir.path();
        let ring_path = shm.join("7.ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        MmapFrameRing::create(&ring_path, cfg).expect("create ring");
        registry.rescan().await;
        registry.record_display_size(7, 3, 640, 360).await;

        std::fs::remove_file(&ring_path).unwrap();
        registry.rescan().await;
        assert!(registry.get(7).await.is_none());
        MmapFrameRing::create(&ring_path, cfg).expect("recreate ring");
        registry.rescan().await;
        let back = registry.get(7).await.expect("camera back");
        assert!(back.display_sizes.lock().await.is_empty());
    }

    // The force-render profiling override keeps a peerless camera subscribed
    // (so the plugin renders + reports telemetry), and clearing it releases the
    // camera again — the cleanup path POST /profile/render?on=false relies on.
    #[tokio::test]
    async fn force_render_overrides_idle_subscription() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&dir.path().join("1.ring"), cfg).expect("create ring");
        let registry = CameraRegistry::new(dir.path().to_path_buf());
        registry.rescan().await;
        let cam = registry.get(1).await.expect("camera attached from ring");
        let cams = vec![cam.clone()];

        // Default: no force, no peer-tracks → camera stays unsubscribed.
        registry.refresh_idle_subscriptions(&cams).await;
        assert!(
            !cam.control.lock().await.subscribed,
            "idle camera is not subscribed by default"
        );

        // Force-render on → subscribed even with zero subscribers (renders for
        // profiling, no peer needed).
        registry.set_force_render(true);
        registry.refresh_idle_subscriptions(&cams).await;
        assert!(
            cam.control.lock().await.subscribed,
            "force_render keeps the camera subscribed without a peer"
        );

        // Force-render off → cleanup releases the camera again.
        registry.set_force_render(false);
        registry.refresh_idle_subscriptions(&cams).await;
        assert!(
            !cam.control.lock().await.subscribed,
            "clearing force_render releases the camera (cleanup path)"
        );
    }

    /// What the plugin would read: the subscribed byte of the camera's control
    /// block on disk.
    fn published_subscribed(dir: &std::path::Path, flight_id: u32) -> bool {
        let bytes = std::fs::read(dir.join(format!("{flight_id}.control.bin"))).expect("block");
        crate::shared_mem::control::decode(&bytes)
            .expect("decodes")
            .subscribed
    }

    async fn registry_with_camera(
        flight_id: u32,
    ) -> (tempfile::TempDir, CameraRegistry, Arc<CameraState>) {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&dir.path().join(format!("{flight_id}.ring")), cfg)
            .expect("create ring");
        let registry = CameraRegistry::new(dir.path().to_path_buf());
        registry.rescan().await;
        let cam = registry.get(flight_id).await.expect("camera attached");
        (dir, registry, cam)
    }

    /* The last viewer's release reads zero viewers and then writes
    subscribed=false. A viewer binding between the two leaves a camera asleep
    with a viewer on it, and no viewer has reason to subscribe again. */
    #[tokio::test]
    async fn a_camera_put_to_sleep_under_a_viewer_wakes_on_the_next_tick() {
        let (dir, registry, cam) = registry_with_camera(1).await;
        let cams = vec![cam.clone()];

        cam.subscribers.store(1, Ordering::Release);
        registry.set_subscribed(1, true).await;
        registry.set_subscribed(1, false).await;

        registry.refresh_idle_subscriptions(&cams).await;
        assert!(cam.control.lock().await.subscribed, "woken for its viewer");
        assert!(
            published_subscribed(dir.path(), 1),
            "and the plugin is told"
        );

        cam.subscribers.store(0, Ordering::Release);
        registry.refresh_idle_subscriptions(&cams).await;
        assert!(
            !cam.control.lock().await.subscribed,
            "asleep once it leaves"
        );
        assert!(!published_subscribed(dir.path(), 1));
    }

    /* Writers racing on one camera must leave the block saying what the state
    says. A flush of a state read before another writer's change would put the
    plugin to sleep while the sidecar believes it awake, and since no later
    write sees a transition, nothing would correct it. */
    #[tokio::test(flavor = "multi_thread", worker_threads = 4)]
    async fn racing_control_writes_publish_the_final_state() {
        let (dir, registry, cam) = registry_with_camera(1).await;
        let registry = Arc::new(registry);
        for round in 0..2000u32 {
            let writers: Vec<_> = (0..4u32)
                .map(|w| {
                    let registry = registry.clone();
                    tokio::spawn(async move {
                        if w % 2 == 0 {
                            registry.set_subscribed(1, (round + w / 2) % 2 == 0).await;
                        } else {
                            registry.record_display_size(1, w, 640, 360).await;
                        }
                    })
                })
                .collect();
            for writer in writers {
                writer.await.expect("writer");
            }
            assert_eq!(
                published_subscribed(dir.path(), 1),
                cam.control.lock().await.subscribed,
                "block and state differ after round {round}"
            );
        }
    }

    /* A control block lost from under the sidecar leaves it writing to a file the
    plugin can no longer open, so the camera never wakes, and nothing on this
    side looks wrong. */
    #[tokio::test]
    async fn a_silent_feed_gets_its_control_block_and_a_keyframe_back() {
        let (dir, registry, cam) = registry_with_camera(1).await;
        cam.subscribers.store(1, Ordering::Release);
        registry.set_subscribed(1, true).await;
        let block = dir.path().join("1.control.bin");
        std::fs::remove_file(&block).expect("block lost");

        let t = Instant::now();
        registry.recover_silent_feeds(t).await;
        assert!(!block.exists(), "not silent long enough yet");

        registry
            .recover_silent_feeds(t + crate::feed_watch::SILENT_AFTER)
            .await;
        assert!(published_subscribed(dir.path(), 1), "the plugin is told");
        assert!(cam.full.keyframe_gate.lock().unwrap().pending());
    }

    /// A viewer's feed that is moving, or a camera nobody watches, is left alone.
    #[tokio::test]
    async fn the_silent_feed_recovery_leaves_healthy_cameras_alone() {
        let (dir, registry, cam) = registry_with_camera(1).await;
        let t = Instant::now();
        registry.recover_silent_feeds(t).await;
        registry
            .recover_silent_feeds(t + crate::feed_watch::SILENT_AFTER)
            .await;
        assert!(!dir.path().join("1.control.bin").exists(), "no viewer");
        assert!(!cam.full.keyframe_gate.lock().unwrap().pending());
    }

    /// The persistent rate fields serialise to the camelCase keys the
    /// plugin parses (`panYawRate`/`panPitchRate`/`zoomRate`), and `None`
    /// (the "unchanged" sentinel) is omitted so the plugin keeps the last
    /// rate rather than reading a spurious zero.
    #[test]
    fn control_state_serialises_rate_fields_camel_case() {
        let ctrl = ControlState {
            subscribed: true,
            pan_yaw_rate: Some(0.5),
            pan_pitch_rate: Some(-1.0),
            zoom_rate: Some(0.0),
            ..Default::default()
        };
        let s = serde_json::to_string(&ctrl).unwrap();
        assert!(s.contains("\"panYawRate\":0.5"), "got {s}");
        assert!(s.contains("\"panPitchRate\":-1"), "got {s}");
        assert!(s.contains("\"zoomRate\":0"), "got {s}");

        // None on every rate => keys omitted (plugin treats absence as
        // "rate unchanged"). The seq counters are always present (the
        // plugin keys absolute-apply off their *change*, so absence would
        // be ambiguous).
        let blank = ControlState::default();
        let s = serde_json::to_string(&blank).unwrap();
        assert!(!s.contains("panYawRate"), "got {s}");
        assert!(!s.contains("zoomRate"), "got {s}");
        assert!(s.contains("\"panSeq\":0"), "got {s}");
        assert!(s.contains("\"fovSeq\":0"), "got {s}");
    }

    /// The disconnect deadman: `zero_rates` writes an explicit `Some(0.0)`
    /// stop on every rate axis (not `None`, which the plugin would read as
    /// "unchanged" and keep running), flushes it to the control file, and
    /// leaves the absolute pan/fov targets untouched.
    #[tokio::test]
    async fn zero_rates_writes_explicit_stop() {
        let dir = tempfile::tempdir().expect("tempdir");
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&dir.path().join("1.ring"), cfg).expect("create ring");
        let registry = CameraRegistry::new(dir.path().to_path_buf());
        registry.rescan().await;
        let cam = registry.get(1).await.expect("camera attached from ring");

        // Arrange: a camera mid-hold with a non-zero rate and a framed
        // absolute pan we expect to survive the deadman.
        {
            let mut ctrl = cam.control.lock().await;
            ctrl.pan_yaw_rate = Some(0.8);
            ctrl.zoom_rate = Some(-0.5);
            ctrl.pan_yaw = Some(12.0);
            ctrl.pan_seq = 3;
            ctrl.fov_seq = 4;
        }

        registry.zero_rates(1).await;

        let ctrl = cam.control.lock().await;
        assert_eq!(ctrl.pan_yaw_rate, Some(0.0));
        assert_eq!(ctrl.pan_pitch_rate, Some(0.0));
        assert_eq!(ctrl.zoom_rate, Some(0.0));
        assert_eq!(ctrl.pan_yaw, Some(12.0), "absolute pan must be untouched");
        // The deadman must NOT bump the absolute seqs — otherwise the plugin
        // would re-apply the stale absolute and snap back to it on the very
        // stop the deadman is issuing.
        assert_eq!(ctrl.pan_seq, 3, "deadman must not bump pan_seq");
        assert_eq!(ctrl.fov_seq, 4, "deadman must not bump fov_seq");

        // The stop reached the shared-memory control block (the plugin reads
        // it each frame). Decode the raw bytes and confirm the zeroed rates
        // and the surviving absolute pan / seqs.
        let bytes = tokio::fs::read(dir.path().join("1.control.bin"))
            .await
            .expect("control block flushed");
        let snap = crate::shared_mem::control::decode(&bytes).expect("decodes");
        assert_eq!(snap.pan_yaw_rate, Some(0.0));
        assert_eq!(snap.pan_pitch_rate, Some(0.0));
        assert_eq!(snap.zoom_rate, Some(0.0));
        assert_eq!(snap.pan_yaw, Some(12.0), "absolute pan must be untouched");
        assert_eq!(snap.pan_seq, 3, "deadman must not bump pan_seq");
        assert_eq!(snap.fov_seq, 4, "deadman must not bump fov_seq");
    }

    async fn registry_with_one_camera(
        dir: &tempfile::TempDir,
    ) -> (CameraRegistry, Arc<CameraState>) {
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&dir.path().join("1.ring"), cfg).expect("create ring");
        let registry = CameraRegistry::new(dir.path().to_path_buf());
        registry.rescan().await;
        let cam = registry.get(1).await.expect("camera attached from ring");
        (registry, cam)
    }

    fn ship_anchor(id: &str) -> crate::protocol::Anchor {
        crate::protocol::Anchor {
            id: id.into(),
            kind: crate::protocol::AnchorKind::Vessel,
            vessel: Some(77),
            part: None,
            offset: None,
            body: None,
            latitude: None,
            longitude: None,
            altitude: None,
            direction: None,
            vector: None,
            orientation: None,
            occlusion: Some(true),
            margin_m: None,
            kinematics: None,
        }
    }

    async fn anchors_on_disk(dir: &tempfile::TempDir) -> serde_json::Value {
        let bytes = tokio::fs::read(dir.path().join(COMMANDS_FILE))
            .await
            .unwrap();
        serde_json::from_slice::<serde_json::Value>(&bytes).unwrap()["anchors"].clone()
    }

    /// A client's anchors reach the plugin in the commands file under its
    /// owner tag, an unknown camera or an oversized set is refused, and the
    /// client's departure clears them on every camera at once.
    #[tokio::test]
    async fn anchors_are_written_per_client_and_forgotten_with_it() {
        use crate::protocol::SetAnchorsPayload;
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        registry.reset_anchors().await;
        assert_eq!(anchors_on_disk(&dir).await, serde_json::json!([]));

        registry
            .set_anchors(
                5,
                SetAnchorsPayload {
                    flight_id: 1,
                    anchors: Some(vec![ship_anchor("ship")]),
                },
            )
            .await
            .unwrap();
        let on_disk = anchors_on_disk(&dir).await;
        assert_eq!(on_disk[0]["owner"], registry.anchor_owner(5));
        assert_eq!(on_disk[0]["flightId"], 1);
        assert_eq!(on_disk[0]["anchors"][0]["id"], "ship");

        let unknown = registry
            .set_anchors(
                5,
                SetAnchorsPayload {
                    flight_id: 999,
                    anchors: Some(vec![ship_anchor("ship")]),
                },
            )
            .await;
        assert!(unknown.is_err(), "no such camera");
        let too_many: Vec<_> = (0..17).map(|i| ship_anchor(&format!("a{i}"))).collect();
        assert!(registry
            .set_anchors(
                5,
                SetAnchorsPayload {
                    flight_id: 1,
                    anchors: Some(too_many),
                },
            )
            .await
            .is_err());
        assert_eq!(anchors_on_disk(&dir).await[0]["anchors"][0]["id"], "ship");

        registry.forget_anchors_all(5).await;
        assert_eq!(anchors_on_disk(&dir).await, serde_json::json!([]));
    }

    /// `apply_viewer_quality` stores the preset's viewer level, flushes it
    /// to the plugin's control block, and marks the camera dirty for the
    /// all-peers broadcast. Multi-peer policy is last write wins: a second
    /// apply (from any peer) replaces the first, and clearing (auto)
    /// removes the field from the block entirely.
    /// A recording's size hold reaches the plugin, and a force lifts the
    /// viewer quality clamp for its duration without forgetting it.
    #[tokio::test]
    async fn size_hold_and_force_shape_what_the_plugin_reads() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        let read = || async {
            let bytes = tokio::fs::read(dir.path().join("1.control.bin"))
                .await
                .expect("control block flushed");
            crate::shared_mem::control::decode(&bytes).expect("decodes")
        };
        registry
            .apply_viewer_quality(1, Some(QualityPreset::ThreeQuarter))
            .await
            .expect("apply");

        registry.set_size_hold(1, 5, true).await;
        let snap = read().await;
        assert!(snap.size_held);
        assert_eq!(snap.viewer_level, Some(1), "a hold alone leaves the clamp");

        registry.set_forced_full_res(1, 5, true).await;
        assert_eq!(read().await.viewer_level, None, "forced: clamp lifted");

        /* Any later flush keeps both, whichever setter triggered it. */
        registry
            .apply_viewer_quality(1, Some(QualityPreset::Half))
            .await
            .expect("apply");
        let snap = read().await;
        assert!(snap.size_held);
        assert_eq!(snap.viewer_level, None);
        let published = registry.protocol_state(1).await.expect("state");
        assert_eq!(
            published.viewer_quality, None,
            "viewers see the preset as lifted"
        );

        /* The peer leaving releases both; the stored clamp comes back. */
        registry.forget_forced(1, 5).await;
        let snap = read().await;
        assert!(!snap.size_held);
        assert_eq!(snap.viewer_level, Some(2));
        let published = registry.protocol_state(1).await.expect("state");
        assert_eq!(published.viewer_quality, Some(QualityPreset::Half));
    }

    fn resume(client: &str, forced: &[u32], held: &[u32]) -> ResumePayload {
        ResumePayload {
            client_id: client.into(),
            forced: forced.to_vec(),
            held: held.to_vec(),
        }
    }

    /// A reconnect inside the grace never lets the plugin see the force or
    /// hold drop, so a recorded camera keeps its size across it.
    #[tokio::test]
    async fn a_resuming_client_takes_over_its_force_and_hold_with_no_gap() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        let read = || async {
            let bytes = tokio::fs::read(dir.path().join("1.control.bin"))
                .await
                .expect("control block flushed");
            crate::shared_mem::control::decode(&bytes).expect("decodes")
        };
        registry.resume_client(5, &resume("c1", &[1], &[1])).await;
        registry.set_forced_full_res(1, 5, true).await;
        registry.set_size_hold(1, 5, true).await;

        let t0 = Instant::now();
        registry.depart_peer(5, t0).await;
        assert!(read().await.size_held, "kept while the client may return");
        assert!(cam.forced_full_res.lock().await.contains(&5));
        registry.expire_departed(t0 + RESUME_GRACE / 2).await;
        assert!(read().await.size_held);

        registry.resume_client(6, &resume("c1", &[1], &[1])).await;
        assert!(read().await.size_held);
        assert_eq!(*cam.forced_full_res.lock().await, [6].into());
        assert_eq!(*cam.size_holds.lock().await, [6].into());
        /* The grace ending later does not touch the new connection's entries. */
        registry.expire_departed(t0 + RESUME_GRACE * 2).await;
        assert!(read().await.size_held);
        assert_eq!(*cam.forced_full_res.lock().await, [6].into());
    }

    #[tokio::test]
    async fn a_client_that_does_not_return_is_released_after_the_grace() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        registry.resume_client(5, &resume("c1", &[1], &[1])).await;
        registry.set_forced_full_res(1, 5, true).await;
        registry.set_size_hold(1, 5, true).await;

        let t0 = Instant::now();
        registry.depart_peer(5, t0).await;
        registry.expire_departed(t0 + RESUME_GRACE).await;
        assert!(cam.forced_full_res.lock().await.is_empty());
        assert!(cam.size_holds.lock().await.is_empty());
        /* Too late: nothing left to take over. */
        registry.resume_client(6, &resume("c1", &[1], &[1])).await;
        assert!(cam.size_holds.lock().await.is_empty());
    }

    #[tokio::test]
    async fn a_resume_keeps_only_what_the_client_still_asks_for() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        registry.resume_client(5, &resume("c1", &[1], &[1])).await;
        registry.set_forced_full_res(1, 5, true).await;
        registry.set_size_hold(1, 5, true).await;
        registry.depart_peer(5, Instant::now()).await;

        /* The recording stopped while disconnected: the force stays, the hold goes. */
        registry.resume_client(6, &resume("c1", &[1], &[])).await;
        assert_eq!(*cam.forced_full_res.lock().await, [6].into());
        assert!(cam.size_holds.lock().await.is_empty());
    }

    #[tokio::test]
    async fn an_unnamed_or_goodbye_peer_is_released_at_once() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        registry.set_size_hold(1, 5, true).await;
        registry.depart_peer(5, Instant::now()).await;
        assert!(
            cam.size_holds.lock().await.is_empty(),
            "never named a client"
        );

        registry.resume_client(7, &resume("c2", &[], &[1])).await;
        registry.set_size_hold(1, 7, true).await;
        registry.forget_client(7).await;
        registry.depart_peer(7, Instant::now()).await;
        assert!(cam.size_holds.lock().await.is_empty(), "said goodbye");
    }

    /// The new connection resumed before the old one was reaped: the old
    /// one's entries go at once, as the new one already holds what it needs.
    #[tokio::test]
    async fn an_old_connection_reaped_after_its_client_resumed_is_released_at_once() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        registry.resume_client(5, &resume("c1", &[], &[1])).await;
        registry.set_size_hold(1, 5, true).await;
        registry.resume_client(6, &resume("c1", &[], &[1])).await;
        registry.set_size_hold(1, 6, true).await;

        registry.depart_peer(5, Instant::now()).await;
        assert_eq!(*cam.size_holds.lock().await, [6].into());
    }

    #[tokio::test]
    async fn apply_viewer_quality_flushes_and_marks_dirty() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;

        registry
            .apply_viewer_quality(1, Some(QualityPreset::Half))
            .await
            .expect("apply");
        assert_eq!(cam.control.lock().await.viewer_level, Some(2));
        let bytes = tokio::fs::read(dir.path().join("1.control.bin"))
            .await
            .expect("control block flushed");
        let snap = crate::shared_mem::control::decode(&bytes).expect("decodes");
        assert_eq!(snap.viewer_level, Some(2), "half preset = viewer level 2");
        assert_eq!(registry.take_dirty_cameras().await, vec![1]);
        assert!(
            registry.take_dirty_cameras().await.is_empty(),
            "dirty set drains"
        );

        // Last write wins: another peer's quarter replaces half.
        registry
            .apply_viewer_quality(1, Some(QualityPreset::Quarter))
            .await
            .expect("apply");
        let bytes = tokio::fs::read(dir.path().join("1.control.bin"))
            .await
            .unwrap();
        let snap = crate::shared_mem::control::decode(&bytes).expect("decodes");
        assert_eq!(snap.viewer_level, Some(3));

        // Auto clears the clamp (absent in the block, not zero).
        registry.apply_viewer_quality(1, None).await.expect("apply");
        let bytes = tokio::fs::read(dir.path().join("1.control.bin"))
            .await
            .unwrap();
        let snap = crate::shared_mem::control::decode(&bytes).expect("decodes");
        assert_eq!(snap.viewer_level, None);
    }

    #[tokio::test]
    async fn apply_viewer_quality_rejects_unknown_camera() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        let err = registry
            .apply_viewer_quality(999, Some(QualityPreset::Full))
            .await
            .expect_err("unknown camera must error");
        assert!(err.contains("999"), "got {err}");
        assert!(
            registry.take_dirty_cameras().await.is_empty(),
            "a rejected request must not broadcast"
        );
    }

    /// The state pushed for a viewer-quality change carries the preset and
    /// preserves the viewer's other control state (a quality request must
    /// not clobber subscriptions / layers / fov, mirroring how every other
    /// setter composes through the shared ControlState).
    #[tokio::test]
    async fn protocol_state_carries_viewer_quality() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        {
            let mut ctrl = cam.control.lock().await;
            ctrl.subscribed = true;
            ctrl.fov = Some(42.0);
        }

        registry
            .apply_viewer_quality(1, Some(QualityPreset::ThreeQuarter))
            .await
            .expect("apply");

        let state = registry.protocol_state(1).await.expect("state");
        assert_eq!(state.viewer_quality, Some(QualityPreset::ThreeQuarter));
        // No plugin status yet: effective == requested, so nothing is limited.
        assert_eq!(state.quality_limited_by, None);
        let ctrl = cam.control.lock().await;
        assert!(ctrl.subscribed, "quality apply must not clobber subscribed");
        assert_eq!(ctrl.fov, Some(42.0), "quality apply must not clobber fov");
    }

    /// The configured capture size rides every camera state, so a viewer can
    /// keep the feed at its shape without a discovery call.
    #[tokio::test]
    async fn protocol_state_carries_configured_capture_size() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        let state = registry.protocol_state(1).await.expect("state");
        assert_eq!(state.max_width, Some(cam.max_width));
        assert_eq!(state.max_height, Some(cam.max_height));
    }

    /// Once the plugin reports effective dims below the viewer's target,
    /// the broadcast flags `qualityLimitedBy: "throttled"`; when the
    /// adaptive controller recovers to (or above) the viewer target the
    /// flag clears. The viewer request itself never *causes* the flag.
    #[tokio::test]
    async fn protocol_state_reports_throttled_from_status() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        registry
            .apply_viewer_quality(1, Some(QualityPreset::Half))
            .await
            .expect("apply");

        let write_status = |render_w: u32, render_h: u32| {
            let path = dir.path().join("global.status.json");
            let body = format!(
                r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[{{"flightId":1,"renderWidth":{render_w},"renderHeight":{render_h},"operatorWidth":1024,"operatorHeight":576,"layers":["NEAR"],"operatorLayers":["NEAR"],"fov":60.0,"panYaw":0.0,"panPitch":0.0}}]}}"#
            );
            std::fs::write(path, body).unwrap();
        };

        // Plugin honors the half preset exactly (1024 * 0.5 = 512): not limited.
        write_status(512, 288);
        registry.poll_status().await;
        let state = registry.protocol_state(1).await.expect("state");
        assert_eq!(state.render_width, 512);
        assert_eq!(state.quality_limited_by, None, "request honored");

        // Adaptive shed demotes below the viewer target: throttled.
        write_status(256, 144);
        registry.poll_status().await;
        let state = registry.protocol_state(1).await.expect("state");
        assert_eq!(state.viewer_quality, Some(QualityPreset::Half));
        assert_eq!(state.quality_limited_by.as_deref(), Some("throttled"));
    }

    /// The pure expected-width computation: viewer scale applied to the
    /// operator ceiling, floored to 16 like the plugin's QualityClamp.
    #[test]
    fn quality_limited_reason_thresholds() {
        use QualityPreset::*;
        // Auto: limited only below the operator ceiling.
        assert_eq!(quality_limited_reason(1024, 1024, None), None);
        assert_eq!(
            quality_limited_reason(1024, 768, None).as_deref(),
            Some("throttled")
        );
        // Half of 1024 = 512: exact match honored, below = throttled.
        assert_eq!(quality_limited_reason(1024, 512, Some(Half)), None);
        assert_eq!(
            quality_limited_reason(1024, 496, Some(Half)).as_deref(),
            Some("throttled")
        );
        // Render above the target (shed gentler than the preset) is fine.
        assert_eq!(quality_limited_reason(1024, 768, Some(Half)), None);
        // Other products floor to 16, matching the plugin's ScaleDimension.
        assert_eq!(quality_limited_reason(1280, 960, Some(ThreeQuarter)), None);
        assert_eq!(quality_limited_reason(1040, 768, Some(ThreeQuarter)), None);
    }

    /* Tombstone-pruning fixture: a part camera whose ring + manifest the test
    drives directly, standing in for the plugin. */
    struct TombstoneRig {
        dir: tempfile::TempDir,
        registry: CameraRegistry,
    }

    impl TombstoneRig {
        fn new() -> Self {
            let dir = tempfile::tempdir().expect("tempdir");
            let registry = CameraRegistry::new(dir.path().to_path_buf());
            Self { dir, registry }
        }

        fn manifest(&self, id: u32, lifecycle: &str) {
            let content = format!(
                r#"{{"lifecycle":"{lifecycle}","flight_id":{id},"part_name":"hc.booster","part_title":"BoosterCam","camera_name":"BoosterCam","vessel_name":"LFV-2 Wave","supports_zoom":false,"fov":60.0,"fov_min":10.0,"fov_max":90.0,"supports_pan":false,"pan_yaw_min":0.0,"pan_yaw_max":0.0,"pan_pitch_min":0.0,"pan_pitch_max":0.0}}"#,
            );
            std::fs::write(self.dir.path().join(format!("{id}.info.json")), content).unwrap();
        }

        fn spawn(&self, id: u32) {
            let cfg = MmapRingConfig {
                slot_count: 4,
                max_width: 64,
                max_height: 64,
            };
            MmapFrameRing::create(&self.dir.path().join(format!("{id}.ring")), cfg)
                .expect("create ring");
            self.manifest(id, "active");
        }

        /* Plugin destruction path: tombstone first, then the ring goes. */
        fn destroy(&self, id: u32) {
            self.manifest(id, "destroyed");
            std::fs::remove_file(self.dir.path().join(format!("{id}.ring"))).unwrap();
        }

        /* Plugin normal-teardown path: ring and manifest both deleted. */
        fn teardown(&self, id: u32) {
            let _ = std::fs::remove_file(self.dir.path().join(format!("{id}.ring")));
            let _ = std::fs::remove_file(self.dir.path().join(format!("{id}.info.json")));
        }

        /* One consume-loop rescan tick, including the acknowledgement the
        loop sends after broadcasting a destruction. */
        async fn tick(&self) -> RescanOutcome {
            let outcome = self.registry.rescan().await;
            for id in &outcome.newly_destroyed {
                self.registry.acknowledge_destruction(*id).await;
            }
            outcome
        }

        async fn lifecycles(&self) -> Vec<(u32, CameraLifecycle)> {
            self.registry
                .list()
                .await
                .into_iter()
                .map(|c| (c.flight_id, c.lifecycle))
                .collect()
        }
    }

    /* A kept camera's part ends in the status file alone: the listed camera
    is updated where it stands, with no new attach and no tombstone. */
    #[tokio::test]
    async fn a_part_ending_updates_the_listed_camera_in_place() {
        let rig = TombstoneRig::new();
        rig.spawn(7);
        rig.tick().await;
        let status = |end: &str| {
            let json = format!(
                r#"{{"kspFps":60,"shedLevel":0,"cameras":[{{"flightId":7,{end}"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"fov":60}}]}}"#
            );
            std::fs::write(rig.dir.path().join("global.status.json"), json).unwrap();
        };
        let ends = |s: &ProtocolCameraState| (s.part_end_ut, s.part_destroyed);

        status("");
        let live = rig.registry.poll_status().await.changed_cameras;
        assert_eq!(ends(&live[0]), (None, None));
        let json = serde_json::to_string(&live[0]).unwrap();
        assert!(!json.contains("partEndUt") && !json.contains("partDestroyed"));

        for (end, destroyed) in [(1234.5, true), (2000.25, false)] {
            status(&format!(
                r#""partEndUt":{end},"partDestroyed":{destroyed},"#
            ));
            let outcome = rig.tick().await;
            assert!(outcome.attached.is_empty() && outcome.removed.is_empty());
            assert!(outcome.newly_destroyed.is_empty());
            let sent = rig.registry.poll_status().await.changed_cameras;
            assert_eq!(sent.len(), 1, "viewers are told once");
            assert_eq!(ends(&sent[0]), (Some(end), Some(destroyed)));
            assert_eq!(sent[0].lifecycle, CameraLifecycle::Active);
            assert_eq!(sent[0].attach, live[0].attach);
            assert!(rig.registry.poll_status().await.changed_cameras.is_empty());
            /* A viewer arriving later is told as well, by either route. */
            let state = rig.registry.protocol_state(7).await.unwrap();
            assert_eq!(ends(&state), (Some(end), Some(destroyed)));
            let listed = &rig.registry.list().await[0];
            assert_eq!(
                (listed.part_end_ut, listed.part_destroyed),
                (Some(end), Some(destroyed))
            );
        }

        status("");
        let back = rig.registry.poll_status().await.changed_cameras;
        assert_eq!(ends(&back[0]), (None, None), "a live part clears both");
    }

    #[tokio::test]
    async fn destroyed_tombstone_survives_quiet_rescans() {
        let rig = TombstoneRig::new();
        rig.spawn(1);
        rig.spawn(2);
        rig.tick().await;
        rig.destroy(1);
        rig.tick().await;
        for _ in 0..3 {
            rig.tick().await;
        }
        assert_eq!(
            rig.lifecycles().await,
            vec![
                (1, CameraLifecycle::Destroyed),
                (2, CameraLifecycle::Active)
            ],
            "a destroyed camera keeps its SIGNAL LOST entry while nothing else changes"
        );
    }

    #[tokio::test]
    async fn destroyed_tombstone_survives_churn_in_its_own_tick() {
        let rig = TombstoneRig::new();
        rig.spawn(1);
        rig.spawn(2);
        rig.tick().await;
        // Same tick: camera 1 destroyed, camera 2 torn down normally.
        rig.destroy(1);
        rig.teardown(2);
        let outcome = rig.tick().await;
        assert_eq!(outcome.removed, vec![2]);
        assert_eq!(
            rig.lifecycles().await,
            vec![(1, CameraLifecycle::Destroyed)],
            "a tombstone first seen this tick must reach peers before any prune"
        );
    }

    /* The playtest leak: each relaunch left the old craft's tombstones in the
    list forever. A relaunch tears the surviving rings down normally (here a
    probe camera) while the old pair sits as tombstones, and attaches a new
    craft. */
    #[tokio::test]
    async fn destroyed_tombstones_pruned_across_four_relaunches() {
        let rig = TombstoneRig::new();
        let mut live = vec![10u32, 11];
        let mut probe = 99u32;
        for id in live.iter().chain([&probe]) {
            rig.spawn(*id);
        }
        rig.tick().await;
        for launch in 1..=4u32 {
            for id in &live {
                rig.destroy(*id);
            }
            rig.tick().await;
            rig.teardown(probe);
            let next = vec![10 + launch * 2, 11 + launch * 2];
            probe = 99 + launch;
            for id in next.iter().chain([&probe]) {
                rig.spawn(*id);
            }
            let outcome = rig.tick().await;
            for id in &live {
                assert!(
                    outcome.removed.contains(id),
                    "pruned tombstone {id} must be reported so peers get a fresh snapshot"
                );
            }
            live = next;
        }
        let mut expected: Vec<_> = live
            .iter()
            .chain([&probe])
            .map(|id| (*id, CameraLifecycle::Active))
            .collect();
        expected.sort_unstable_by_key(|(id, _)| *id);
        assert_eq!(
            rig.lifecycles().await,
            expected,
            "only the current launch's cameras remain"
        );
    }

    #[tokio::test]
    async fn attach_only_rescan_keeps_acknowledged_tombstone() {
        let rig = TombstoneRig::new();
        rig.spawn(1);
        rig.tick().await;
        rig.destroy(1);
        rig.tick().await;
        // Staging or docking attaches a new camera without any teardown.
        rig.spawn(2);
        let outcome = rig.tick().await;
        assert_eq!(outcome.attached, vec![2]);
        assert!(outcome.removed.is_empty());
        assert_eq!(
            rig.lifecycles().await,
            vec![
                (1, CameraLifecycle::Destroyed),
                (2, CameraLifecycle::Active)
            ],
            "an attach alone is not a craft change"
        );
    }

    #[tokio::test]
    async fn destroyed_tombstone_pruned_on_vessel_change_teardown() {
        let rig = TombstoneRig::new();
        rig.spawn(1);
        rig.spawn(2);
        rig.tick().await;
        rig.destroy(1);
        rig.tick().await;
        // Vessel switch to a craft with no cameras: camera 2 torn down normally.
        rig.teardown(2);
        let outcome = rig.tick().await;
        assert_eq!(outcome.removed, vec![1, 2]);
        assert!(rig.lifecycles().await.is_empty());
    }

    #[tokio::test]
    async fn prune_tombstones_drops_only_acknowledged_destroyed_entries() {
        let rig = TombstoneRig::new();
        rig.spawn(1);
        rig.spawn(2);
        rig.tick().await;
        rig.destroy(1);
        rig.tick().await;
        assert_eq!(rig.registry.prune_tombstones().await, vec![1]);
        assert_eq!(
            rig.lifecycles().await,
            vec![(2, CameraLifecycle::Active)],
            "live cameras are untouched by a tombstone prune"
        );
        assert!(rig.registry.prune_tombstones().await.is_empty());
    }

    fn write_rate_status(dir: &std::path::Path, extra: &str) {
        let body = format!(
            r#"{{"kspFps":60.0,"shedLevel":0{extra},"cameras":[{{"flightId":1,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64}}]}}"#
        );
        std::fs::write(dir.join("global.status.json"), body).unwrap();
    }

    #[test]
    fn fov_moves_relatively_on_a_narrow_lens_and_by_a_hundredth_on_a_wide_one() {
        assert!(fov_moved(0.02, 0.03), "the narrow end of a tracking lens");
        assert!(fov_moved(0.02, 0.0202));
        assert!(!fov_moved(0.02, 0.02005), "under half a percent");
        assert!(!fov_moved(60.0, 60.005));
        assert!(fov_moved(60.0, 60.02), "a wide lens keeps its 0.01 degrees");
    }

    /// Each poll moves the field by less than the threshold; the sum of them
    /// has to reach clients all the same.
    #[tokio::test]
    async fn slow_zoom_drift_is_measured_from_the_last_value_sent() {
        let dir = tempfile::tempdir().expect("tempdir");
        let shm = dir.path();
        let flight_id: u32 = 5_003;
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 64,
            max_height: 64,
        };
        MmapFrameRing::create(&shm.join(format!("{flight_id}.ring")), cfg).expect("ring");
        let registry = CameraRegistry::new(shm.to_path_buf());
        registry.rescan().await;
        let status_path = shm.join("global.status.json");
        let write = |fov: f32, fov_min: f32| {
            std::fs::write(
                &status_path,
                format!(
                    r#"{{"kspFps":60.0,"shedLevel":0,"cameras":[{{"flightId":{flight_id},"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"fov":{fov},"fovMin":{fov_min}}}]}}"#
                ),
            )
            .unwrap();
        };
        let mut sent = Vec::new();
        for (fov, fov_min) in [
            (1.0, 2.0),
            (1.004, 2.0),
            (1.008, 2.0),
            (1.008, 2.015),
            (1.008, 2.03),
        ] {
            write(fov, fov_min);
            sent.push(!registry.poll_status().await.changed_cameras.is_empty());
        }
        assert_eq!(
            sent,
            vec![true, false, true, false, true],
            "each move under a threshold counts toward the next send"
        );

        let entries = registry.dump_run_logs().await.len();
        write(1.0085, 2.03);
        registry.poll_status().await;
        registry.poll_status().await;
        assert_eq!(
            registry.dump_run_logs().await.len(),
            entries,
            "a camera at rest under the threshold adds no log entries"
        );
        write(1.5, 2.03);
        registry.poll_status().await;
        let log = registry.dump_run_logs().await;
        assert_eq!(log.len(), entries + 1, "a real move is logged");
        assert_eq!(
            log.last().unwrap().status.cameras[0].fov,
            1.5,
            "the log keeps what the game reported"
        );
    }

    #[test]
    fn a_live_fov_limit_moves_only_past_one_percent() {
        assert!(!fov_limit_moved(Some(1.2), Some(1.205)));
        assert!(fov_limit_moved(Some(1.2), Some(1.22)));
        assert!(fov_limit_moved(None, Some(1.2)));
        assert!(!fov_limit_moved(None, None));
    }

    #[test]
    fn effective_fov_prefers_a_usable_live_value() {
        assert_eq!(effective_fov(Some(25.0), 60.0), 25.0);
        assert_eq!(effective_fov(None, 60.0), 60.0);
        assert_eq!(effective_fov(Some(0.0), 60.0), 60.0);
        assert_eq!(effective_fov(Some(f32::NAN), 60.0), 60.0);
        assert_eq!(effective_fov(Some(-5.0), 60.0), 60.0);
    }

    #[tokio::test]
    async fn list_reports_the_live_status_fov() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        let default = info_for(&registry, 1).await.fov;
        std::fs::write(
            dir.path().join("global.status.json"),
            r#"{"kspFps":60.0,"shedLevel":0,"cameras":[{"flightId":1,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"fov":23.5}]}"#,
        )
        .unwrap();
        registry.poll_status().await;
        assert_eq!(info_for(&registry, 1).await.fov, 23.5);
        assert_ne!(default, 23.5);
    }

    /// A command camera's zoom limits move after its manifest is written, so
    /// the status's live limits win over the manifest's in the list and the
    /// state; a camera whose status has none keeps the manifest's.
    #[tokio::test]
    async fn live_status_fov_limits_win_over_the_manifest() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        let manifest = info_for(&registry, 1).await;
        std::fs::write(
            dir.path().join("global.status.json"),
            r#"{"kspFps":60.0,"shedLevel":0,"cameras":[{"flightId":1,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"fov":30,"fovMin":0.02,"fovMax":30}]}"#,
        )
        .unwrap();
        registry.poll_status().await;
        let info = info_for(&registry, 1).await;
        assert_eq!((info.fov_min, info.fov_max), (0.02, 30.0));
        let state = registry.protocol_state(1).await.expect("state");
        assert_eq!((state.fov_min, state.fov_max), (0.02, 30.0));

        std::fs::write(
            dir.path().join("global.status.json"),
            r#"{"kspFps":60.0,"shedLevel":0,"cameras":[{"flightId":1,"renderWidth":64,"renderHeight":64,"operatorWidth":64,"operatorHeight":64,"fov":30}]}"#,
        )
        .unwrap();
        registry.poll_status().await;
        let info = info_for(&registry, 1).await;
        assert_eq!(
            (info.fov_min, info.fov_max),
            (manifest.fov_min, manifest.fov_max)
        );
    }

    async fn info_for(registry: &CameraRegistry, flight_id: u32) -> CameraInfo {
        registry
            .list()
            .await
            .into_iter()
            .find(|c| c.flight_id == flight_id)
            .expect("camera listed")
    }

    /// The target rate mirrors what the plugin was told: 0 while nobody
    /// subscribes, the plugin's primary rate while displayed, and the
    /// background rate while subscribed but undisplayed.
    #[tokio::test]
    async fn target_capture_fps_follows_pacing() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        write_rate_status(
            dir.path(),
            r#","maxCaptureFps":24.0,"backgroundCaptureFps":2.0"#,
        );
        registry.poll_status().await;

        let info = info_for(&registry, 1).await;
        assert_eq!(
            info.target_capture_fps, 0.0,
            "not subscribed, not capturing"
        );
        assert!(!info.displayed);

        registry.set_subscribed(1, true).await;
        registry.set_background_request(9, 2.0).await;
        registry.reflush_all_capture_rates().await;
        let info = info_for(&registry, 1).await;
        assert_eq!(
            info.target_capture_fps, 2.0,
            "undisplayed -> background rate"
        );
        assert!(!info.displayed);

        registry.record_display_size(1, 9, 640, 360).await;
        let info = info_for(&registry, 1).await;
        assert_eq!(info.target_capture_fps, 24.0, "displayed -> primary rate");
        assert!(info.displayed);

        let state = registry.protocol_state(1).await.expect("state");
        assert_eq!(state.target_capture_fps, 24.0);
        assert!(state.displayed);
    }

    /// A plugin that predates `maxCaptureFps` paces at its default 30fps.
    #[tokio::test]
    async fn target_capture_fps_defaults_for_older_plugins() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        write_rate_status(dir.path(), "");
        registry.poll_status().await;
        registry.set_subscribed(1, true).await;
        assert_eq!(info_for(&registry, 1).await.target_capture_fps, 30.0);
    }

    /// A forced feed counts as displayed even with no visible tile.
    #[tokio::test]
    async fn forced_feed_reports_displayed() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, _cam) = registry_with_one_camera(&dir).await;
        registry.set_forced_full_res(1, 3, true).await;
        assert!(info_for(&registry, 1).await.displayed);
    }

    /// Ring sequence advances count as captured frames; the first observation
    /// after attach is only a baseline, so a ring full of old frames cannot spike.
    #[tokio::test]
    async fn ring_sequence_advances_count_as_captured_frames() {
        let (_dir, cam) = attach_camera_for_tracker(7_201).await;
        let t0 = Instant::now();
        cam.note_ring_advance_at(t0, 0, 500);
        assert_eq!(cam.capture_rate.rate_at(t0), 0.0, "baseline only");
        for i in 1..=60u64 {
            cam.note_ring_advance_at(
                t0 + std::time::Duration::from_millis(33 * i),
                499 + i,
                500 + i,
            );
        }
        let r = cam
            .capture_rate
            .rate_at(t0 + std::time::Duration::from_millis(2000));
        assert!((r - 30.0).abs() < 2.0, "got {r}");
    }

    #[tokio::test]
    async fn list_reports_captured_and_sent_rates() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        cam.capture_rate.record(10);
        cam.sent_rate.record(5);
        let info = info_for(&registry, 1).await;
        assert!(info.capture_fps > 0.0);
        assert!(info.sent_fps > 0.0);
        assert!(info.capture_fps > info.sent_fps);
    }

    #[tokio::test]
    async fn keyframe_counters_accumulate() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        cam.note_keyframe_requests(2);
        cam.note_keyframe_requests(1);
        cam.note_keyframe_sent(&cam.full, Instant::now());
        let info = info_for(&registry, 1).await;
        assert_eq!(info.keyframe_requests_received, 3);
        assert_eq!(info.keyframes_sent, 1);
        let state = registry.protocol_state(1).await.expect("state");
        assert_eq!(state.keyframe_requests_received, 3);
        assert_eq!(state.keyframes_sent, 1);
    }

    #[tokio::test]
    async fn display_size_is_none_when_nothing_held() {
        let (_dir, cam) = attach_camera_for_tracker(7_202).await;
        assert!(cam.display_size_report_at(Instant::now()).await.is_none());
        cam.record_display_size(1, 0, 0).await;
        assert!(cam.display_size_report_at(Instant::now()).await.is_none());
    }

    /// The held size is the per-dimension max, aged from the newest report
    /// that contributed to it (a smaller, fresher report does not reset it).
    #[tokio::test]
    async fn display_size_reports_max_and_contributing_age() {
        use std::time::Duration;
        let (_dir, cam) = attach_camera_for_tracker(7_203).await;
        cam.record_display_size(1, 800, 450).await;
        tokio::time::sleep(Duration::from_millis(30)).await;
        cam.record_display_size(2, 200, 200).await;
        let now = Instant::now() + Duration::from_millis(200);
        let ds = cam.display_size_report_at(now).await.expect("held");
        assert_eq!((ds.width, ds.height), (800, 450));
        assert!(
            ds.age_ms >= 230,
            "aged from the 800x450 report, got {}",
            ds.age_ms
        );
        assert!(ds.age_ms < 1000, "got {}", ds.age_ms);

        cam.record_display_size(1, 800, 450).await;
        let ds = cam
            .display_size_report_at(Instant::now())
            .await
            .expect("held");
        assert!(
            ds.age_ms < 30,
            "re-report refreshes the age, got {}",
            ds.age_ms
        );
    }

    #[tokio::test]
    async fn camera_info_serialises_rate_fields_in_camel_case() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_one_camera(&dir).await;
        let v = serde_json::to_value(info_for(&registry, 1).await).unwrap();
        for key in [
            "targetCaptureFps",
            "displayed",
            "captureFps",
            "sentFps",
            "keyframesSent",
            "keyframeRequestsReceived",
        ] {
            assert!(v.get(key).is_some(), "missing {key} in {v}");
        }
        assert!(v["displaySize"].is_null());

        cam.record_display_size(4, 320, 180).await;
        let v = serde_json::to_value(info_for(&registry, 1).await).unwrap();
        assert_eq!(v["displaySize"]["width"], 320);
        assert_eq!(v["displaySize"]["height"], 180);
        assert!(v["displaySize"]["ageMs"].is_number());
    }

    async fn registry_with_hd_camera(
        dir: &tempfile::TempDir,
    ) -> (CameraRegistry, Arc<CameraState>) {
        let cfg = MmapRingConfig {
            slot_count: 4,
            max_width: 1280,
            max_height: 720,
        };
        MmapFrameRing::create(&dir.path().join("1.ring"), cfg).expect("create ring");
        let registry = CameraRegistry::new(dir.path().to_path_buf());
        registry.rescan().await;
        let cam = registry.get(1).await.expect("camera attached from ring");
        (registry, cam)
    }

    async fn written_size(cam: &CameraState) -> Option<(u32, u32)> {
        let ctrl = cam.control.lock().await;
        ctrl.width.zip(ctrl.height)
    }

    /// A viewer going bigger gets the size on the same flush.
    #[tokio::test]
    async fn render_size_grows_at_once() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_hd_camera(&dir).await;
        let t0 = Instant::now();
        cam.record_display_size(1, 320, 180).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();
        assert_eq!(written_size(&cam).await, Some((368, 208)));

        cam.record_display_size(2, 640, 360).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();
        assert_eq!(written_size(&cam).await, Some((656, 368)));
    }

    /// The bigger viewer switching away keeps its size for `SHRINK_HOLD`,
    /// then the camera shrinks on the tick that finds the hold run out.
    #[tokio::test]
    async fn render_size_shrinks_after_the_hold() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_hd_camera(&dir).await;
        let t0 = Instant::now();
        cam.record_display_size(1, 320, 180).await;
        cam.record_display_size(2, 640, 360).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();

        cam.forget_display_size(2).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();
        assert_eq!(written_size(&cam).await, Some((656, 368)), "held");

        registry.settle_render_shrinks(t0 + SHRINK_HOLD / 2).await;
        assert_eq!(written_size(&cam).await, Some((656, 368)), "still held");

        registry.settle_render_shrinks(t0 + SHRINK_HOLD).await;
        assert_eq!(written_size(&cam).await, Some((368, 208)), "hold over");
    }

    /// A smaller report and a withdrawn report hold the same way, and demand
    /// coming back inside the hold leaves the size untouched with no shrink
    /// left pending.
    #[tokio::test]
    async fn render_shrink_is_cancelled_when_demand_returns() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_hd_camera(&dir).await;
        let t0 = Instant::now();
        cam.record_display_size(1, 434, 244).await;
        cam.record_display_size(2, 640, 360).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();

        cam.record_display_size(2, 0, 0).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();
        cam.record_display_size(2, 640, 360).await;
        registry
            .flush_render_size_at(1, t0 + Duration::from_secs(2), false)
            .await
            .unwrap();
        assert_eq!(written_size(&cam).await, Some((656, 368)));

        cam.record_display_size(2, 500, 280).await;
        registry
            .flush_render_size_at(1, t0 + Duration::from_secs(3), false)
            .await
            .unwrap();
        cam.record_display_size(2, 640, 360).await;
        registry
            .flush_render_size_at(1, t0 + Duration::from_secs(5), false)
            .await
            .unwrap();

        registry.settle_render_shrinks(t0 + SHRINK_HOLD * 3).await;
        assert_eq!(written_size(&cam).await, Some((656, 368)));
        assert!(!cam.shrink_delay.lock().unwrap().due(t0 + SHRINK_HOLD * 3));
    }

    /// The last viewer leaving holds its size too, so a quick return costs
    /// no restart; after the hold the camera goes back to the plugin default.
    #[tokio::test]
    async fn last_viewer_leaving_holds_then_releases() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_hd_camera(&dir).await;
        let t0 = Instant::now();
        cam.record_display_size(1, 640, 360).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();

        cam.forget_display_size(1).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();
        assert_eq!(written_size(&cam).await, Some((656, 368)));

        cam.record_display_size(1, 640, 360).await;
        registry
            .flush_render_size_at(1, t0 + Duration::from_secs(4), false)
            .await
            .unwrap();
        assert_eq!(written_size(&cam).await, Some((656, 368)));

        cam.forget_display_size(1).await;
        let left = t0 + Duration::from_secs(6);
        registry.flush_render_size_at(1, left, false).await.unwrap();
        registry.settle_render_shrinks(left + SHRINK_HOLD).await;
        assert_eq!(written_size(&cam).await, None);
    }

    /// The operator's manual cap is an explicit choice and applies at once;
    /// a force grows at once and its release waits like any fall in demand.
    #[tokio::test]
    async fn manual_cap_skips_the_hold_and_force_follows_it() {
        let dir = tempfile::tempdir().expect("tempdir");
        let (registry, cam) = registry_with_hd_camera(&dir).await;
        let t0 = Instant::now();
        cam.record_display_size(1, 640, 360).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();

        registry
            .set_manual_render_size(1, Some((320, 180)))
            .await
            .unwrap();
        assert_eq!(written_size(&cam).await, Some((256, 144)));
        registry.set_manual_render_size(1, None).await.unwrap();
        assert_eq!(written_size(&cam).await, Some((656, 368)));

        cam.set_forced(9, true).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();
        assert_eq!(written_size(&cam).await, Some((1280, 720)));

        cam.set_forced(9, false).await;
        registry.flush_render_size_at(1, t0, false).await.unwrap();
        assert_eq!(written_size(&cam).await, Some((1280, 720)));
        registry.settle_render_shrinks(t0 + SHRINK_HOLD).await;
        assert_eq!(written_size(&cam).await, Some((656, 368)));
    }
}
