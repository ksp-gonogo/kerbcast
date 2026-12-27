// Re-export every type the typeshare codegen emits from the Rust
// protocol module. New code should prefer the higher-level
// `KerbcastClient` re-exported below, but the underlying wire types
// stay available for consumers that want to roll their own transport.
export * from "./__generated__/types";

export {
  KerbcastClient,
  BrowserKerbcastTransport,
  COMMAND_CAMERA_CREATE_TIMEOUT_MS,
  NETWORK_REQUEST_TIMEOUT_MS,
  NetworkRequestError,
  CommandLockedError,
  CommandTargetUnknownError,
  OfferRefusedError,
  RenegotiateRefusedError,
  COMMAND_CAMERA_STATE_WAIT_MS,
  CONTROL_OPEN_TIMEOUT_MS,
  CONTACT_GAP_MS,
  type ContactGap,
  type AutoReconnectOptions,
  type ReconnectProgress,
  type CreateCommandCameraOptions,
  type NetworkRequestOptions,
  type SaveNetworkSpec,
  type BrowserKerbcastTransportOptions,
  type InboundVideoStats,
  type KerbcastCameraHandle,
  type KerbcastClientConfig,
  type KerbcastConnectionState,
  type KerbcastClientEvents,
  type KerbcastCameraEvents,
  type KerbcastTransport,
  type KerbcastPeer,
  type KerbcastPeerOptions,
  type KerbcastDataChannel,
  type EncodedTransform,
  type EncodedTransformContext,
  type EncodedTransformFactory,
  type EncodedTransformOptions,
  type EncodedTransformPath,
  type DiscoveredCamera,
  type NoiseConfig,
} from "./client";

export {
  FRAME_HISTORY_MAX_ENTRIES,
  FRAME_HISTORY_MAX_LAG_UT,
  FRAME_STAMP_HISTORY,
  MAX_UT_EXTRAPOLATION_MS,
  STAMP_TO_DISPLAY_MAX_MS,
  extrapolateCaptureUt,
  type DisplayedFrameUt,
  type FrameStampExtras,
  type FrameUt,
  type FrameUtSource,
} from "./frameUt";

export {
  MAX_ANCHORS_PER_CAMERA,
  KERBCAST_ANCHOR_OWNER,
  COMMAND_AIM_ANCHOR_ID,
  COMMAND_SUBJECT_ANCHOR_ID,
  fitFrame,
  frameToScreen,
  frameLengthToScreen,
  findAnchor,
  anchorPoint,
  type FittedFrame,
  type FrameFit,
} from "./anchors";

export {
  PanZoomController,
  fovSliderScale,
  isLogZoom,
  LOG_ZOOM_RATIO,
  LOG_ZOOM_NUDGE_FACTOR,
  type FovSliderScale,
  type PanZoomCommandSink,
  type PanZoomBounds,
  type PanZoomControllerOptions,
} from "./panZoom";

export {
  RecordingController,
  createMediabunnyTrimmerLoader,
  negotiateMimeType,
  commonUtWindow,
  utToRecordingTimeMs,
  DEFAULT_COVERAGE_TIMEOUT_MS,
  ARM_TIMEOUT_MS,
  KEYFRAME_RETRY_MS,
  SOURCE_LOST_GRACE_MS,
  CAMERA_UNLISTED_GRACE_MS,
  RECONNECT_GRACE_MS,
  videoElementDecodedSizeProbe,
  type ActiveRecordingInfo,
  type DecodedSizeProbe,
  type RecordingClient,
  type RecordingControllerOptions,
  type RecordingHandle,
  type RecordingEndReason,
  type RecordingEndedEvent,
  type RecordingTiming,
  type RecordingsSnapshot,
  type GroupedRecordingHandle,
  type GroupedRecordingStart,
  type GroupTrimmer,
  type TrimmerLoader,
  type UtSample,
  type StartRecordingOptions,
  type StopGroupedRecordingOptions,
} from "./recording";

export { type EncodedFrameCopy } from "./captureClip";

export {
  COMMAND_TRACK_LABELS,
  effectiveCommandTrack,
  commandEventAt,
  formatCommandRange,
  commandCameraLabel,
  commandReadout,
  type EffectiveCommandTrack,
  type CommandCameraAxis,
} from "./commandTrack";

export { countRuleMatches, craftMatchesRule, nameFitsRule, type NetworkRuleCounts } from "./networkRules";
