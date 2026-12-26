using System;

namespace Kerbcast.Api
{
    /**
     * <summary>
     * One camera as it was when the view was taken. Each call returns new views, so changing one
     * changes nothing in the game. Its aim, lens and place are the present ones, also for a camera shown an
     * earlier instant through <see cref="ICommand.SetShownTime"/>: that picture is drawn with the aim recorded
     * at its instant (the present aim when none was recorded), which each frame's own pan and field of view report.
     * </summary>
     */
    public sealed class CameraView
    {
        public uint FlightId { get; set; }

        /** <summary>A part camera, or a command feed (controlled only through <see cref="ICommand"/>).</summary> */
        public CameraKind Kind { get; set; }

        public string Name { get; set; }

        /** <summary>The persistentId of the craft a part camera rides; 0 for a command feed.</summary> */
        public uint VesselPersistentId { get; set; }

        /** <summary>The Vessel.id of the craft a part camera rides; Guid.Empty for a command feed.</summary> */
        public Guid VesselId { get; set; }

        /** <summary>The camera part's flightID, 0 without a part.</summary> */
        public uint PartFlightId { get; set; }

        /** <summary>The camera part's persistentId, 0 without a part.</summary> */
        public uint PartPersistentId { get; set; }

        /** <summary>The part's internal name.</summary> */
        public string PartName { get; set; }

        public string PartTitle { get; set; }

        /** <summary>Whether the camera's part has a docking node: null when it could not be read, false when it has none.</summary> */
        public bool? HasDockingNode { get; set; }

        /** <summary>The docking node's KSP nodeType ("size1"), null without one.</summary> */
        public string DockingNodeType { get; set; }

        /** <summary>The docking node's KSP state ("Ready", "Docked (docker)"), null without one.</summary> */
        public string DockingNodeState { get; set; }

        public bool SupportsZoom { get; set; }
        public bool SupportsPan { get; set; }

        /** <summary>Field of view in degrees; the range below bounds what <see cref="ICameras.SetFov"/> reaches.</summary> */
        public double Fov { get; set; }
        public double FovMin { get; set; }
        public double FovMax { get; set; }

        /** <summary>Pan in degrees; the ranges below bound what <see cref="ICameras.SetPan"/> reaches.</summary> */
        public double PanYaw { get; set; }
        public double PanPitch { get; set; }
        public double PanYawMin { get; set; }
        public double PanYawMax { get; set; }
        public double PanPitchMin { get; set; }
        public double PanPitchMax { get; set; }

        /** <summary>Unit optical axis in KSP's world axes.</summary> */
        public Vec3d Boresight { get; set; }

        /**
         * <summary>
         * The lens relative to its craft's centre of mass, in KSP's world axes: the frame kOS's
         * TARGET:POSITION uses, so a target minus this is the lens-to-target vector. The world position
         * for a command feed.
         * </summary>
         */
        public Vec3d Position { get; set; }

        public TrackMode TrackMode { get; set; }

        /**
         * <summary>
         * Whether something stands between a command feed's lens and the point it aims at, as of its last
         * solve (every rendered frame, and every few seconds otherwise). The raw reading, with no smoothing, so it
         * may flicker at an edge. A command feed reads what it knows: under a world model, the target where the
         * model places it. False for a part camera and for a command feed with no target. Added in API 1.2;
         * check <see cref="KerbcastApi.ApiMinor"/>, since an older Kerbcast leaves it false.
         * </summary>
         */
        public bool Occluded { get; set; }

        /**
         * <summary>
         * The game time (UT) the feed's target last became occluded, NaN while <see cref="Occluded"/> is false.
         * It stays put while one occluder gives way to another. Added in API 1.2.
         * </summary>
         */
        public double OccludedSinceUt { get; set; } = double.NaN;

        /**
         * <summary>
         * The name of what blocks the view, null while <see cref="Occluded"/> is false. Today always a celestial
         * body's name ("Kerbin", "Mun"); a later Kerbcast may name other things, so treat it as display text.
         * Added in API 1.2.
         * </summary>
         */
        public string Occluder { get; set; }

        /** <summary>Whether anyone is watching or recording this camera, or a client keeps it ready: its frames are wanted now. Added in API 1.6.</summary> */
        public bool HasViewers { get; set; }

        /** <summary>The game time (UT) the camera's part ceased to exist, NaN while it exists. Added in API 1.6.</summary> */
        public double PartEndUt { get; set; } = double.NaN;

        /**
         * <summary>
         * True only when Kerbcast saw the camera's part destroyed: a crash, heat, pressure or anything else that made
         * it explode, or a landing in water too hard for it. False while the part exists, and for a part that was
         * unloaded, recovered, terminated, stored or left standing on a wreck, one lost while unloaded or on rails,
         * and any end Kerbcast cannot tell the cause of. It is set the moment the part goes, not when the picture a
         * viewer is shown reaches <see cref="PartEndUt"/>: to a viewer shown an earlier instant it gives the end
         * away. Added in API 1.6.
         * </summary>
         */
        public bool PartDestroyed { get; set; }

        /** <summary>A copy of this view.</summary> */
        public CameraView Clone() => (CameraView)MemberwiseClone();
    }

    /**
     * <summary>
     * A change to which craft exist, as KSP reports it. Guids are Guid.Empty only when Kerbcast never saw
     * the craft. Immutable, so every subscriber can keep the one it was handed.
     * </summary>
     */
    public sealed class IdentityEvent
    {
        public IdentityEvent(IdentityChange change, double ut, uint persistentId, Guid vesselId,
            uint otherPersistentId = 0, Guid otherVesselId = default)
        {
            Change = change;
            Ut = ut;
            PersistentId = persistentId;
            VesselId = vesselId;
            OtherPersistentId = otherPersistentId;
            OtherVesselId = otherVesselId;
        }

        public IdentityChange Change { get; }

        /** <summary>Game time it happened.</summary> */
        public double Ut { get; }

        public uint PersistentId { get; }
        public Guid VesselId { get; }

        /**
         * <summary>
         * The craft a merge carries on as, the one a split left, or a renumbered craft's new id; 0 and
         * Guid.Empty for a destroy or recover.
         * </summary>
         */
        public uint OtherPersistentId { get; }
        public Guid OtherVesselId { get; }

        public override string ToString() =>
            OtherPersistentId == 0
                ? $"{Change} {PersistentId} at {Ut}"
                : $"{Change} {PersistentId} / {OtherPersistentId} at {Ut}";
    }

    /**
     * <summary>
     * Kerbcast's per-save main-render throttle: while on, KSP's own flight cameras stop rendering so the
     * feeds get the GPU. Only Kerbcast implements this.
     * </summary>
     */
    public abstract class ThrottleSettings
    {
        internal ThrottleSettings() { }

        /** <summary>The loaded save's setting, null with no save loaded.</summary> */
        public abstract bool? MainScreen { get; }

        /** <summary>Sets the loaded save's setting, which persists with the save and applies at once. False with no save loaded.</summary> */
        public abstract bool SetMainScreen(bool on);
    }
}
