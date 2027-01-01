using System;
using System.Collections.Generic;

/* Only Kerbcast implements these interfaces, so they grow between minors
   without breaking a consumer. */
namespace Kerbcast.Api
{
    /**
     * <summary>
     * Kerbcast in this scene, from <see cref="KerbcastApi.Instance"/>. Its own members are safe on any
     * thread; <see cref="ICameras"/> and <see cref="ICommand"/> are main thread only.
     * </summary>
     */
    public interface IKerbcast
    {
        ICameras Cameras { get; }
        ICommand Command { get; }

        /** <summary>Whether the video sidecar process is alive. False once it dies, which is when every feed goes black while the mod looks healthy.</summary> */
        bool SidecarAlive { get; }

        /** <summary>Host the feeds and the signalling endpoint listen on.</summary> */
        string BindAddress { get; }

        /** <summary>Port the feeds and the signalling endpoint listen on.</summary> */
        int Port { get; }

        /** <summary>True when only this computer can reach the feeds.</summary> */
        bool BindIsLoopback { get; }
    }

    /**
     * <summary>
     * Cameras and craft identity, with no Unity or KSP types. Main thread only: every member throws
     * InvalidOperationException on another thread. The controls act on part cameras only; command
     * feeds are controlled through <see cref="ICommand"/>.
     * </summary>
     */
    public interface ICameras
    {
        /**
         * <summary>
         * The part cameras on a craft by persistentId, empty when it has none or is unknown. A part that comes away
         * from its craft (staging, a break-up, the loss of the part it hung from) takes its camera onto the new craft
         * under the same <see cref="CameraView.FlightId"/>, and the game's active craft need not be the one it is on:
         * when a craft's root part is lost, the remaining parts form a new craft while the empty one stays active.
         * Follow a camera by its FlightId through <see cref="View"/>, which gives its craft now.
         * </summary>
         */
        IReadOnlyList<CameraView> CamerasFor(uint vesselPersistentId);

        /** <summary>The part cameras on a craft by Vessel.id, empty when it has none or is unknown.</summary> */
        IReadOnlyList<CameraView> CamerasFor(Guid vesselId);

        /**
         * <summary>
         * The part cameras whose part is gone but which can still show an instant from while it existed, empty
         * without <see cref="ICommand.KeepHistory"/>. <see cref="CameraView.VesselPersistentId"/> and
         * <see cref="CameraView.VesselId"/> are the craft the part was last on, <see cref="CameraView.FlightId"/> (the
         * id <see cref="ICommand.SetShownTime"/> takes) and <see cref="CameraView.PartFlightId"/> still hold, and
         * <see cref="CameraView.PartEndUt"/> is set. <see cref="CamerasFor(uint)"/> never lists them. One is kept for
         * KeepHistory's seconds after its part ended, through scene changes, and given no earlier instant it sends black
         * (<see cref="UndrawnReason.Withheld"/> under <see cref="LockOptions.WithholdUnordered"/>, otherwise
         * <see cref="UndrawnReason.PartAbsent"/>).
         *
         * At most 16 are kept. When another part goes with 16 kept, one is dropped to make room: never one with
         * <see cref="CameraView.HasViewers"/>, first one with no earlier instant set through SetShownTime, then the one
         * whose part ended first. With all 16 watched the new one is not kept. A dropped camera's feed ends, it leaves
         * this list and its id answers <see cref="ShownTimeResult.UnknownCamera"/>.
         *
         * Only a camera whose part has ended is kept. When the player switches craft or the flight scene ends, a camera
         * whose part still exists is removed, history kept or not: it is in neither this list nor CamerasFor, its feed
         * ends, and it is listed again only once the player flies that craft again. The exception is a camera left
         * standing on the wreck of the craft the player lost, which is kept.
         *
         * Kept cameras are saved with the history and come back when the save loads, under the same ids, as long as
         * the loaded history still holds their part. Like the history, they then stay until the next KeepHistory call
         * that returns true, or for 30 s of real time in a scene, and from then on for KeepHistory's seconds after
         * their part ended. Added in API 1.6.
         * </summary>
         */
        IReadOnlyList<CameraView> KeptCameras();

        /**
         * <summary>
         * The kerbal cameras, live and kept, with <see cref="CameraView.Kind"/> <see cref="CameraKind.Kerbal"/>. Each
         * follows one kerbal wherever it goes. Set are <see cref="CameraView.FlightId"/> (the id
         * <see cref="ICommand.SetShownTime"/> and <see cref="ICommand.DrawableAt"/> take), <see cref="CameraView.Name"/>,
         * <see cref="CameraView.HasViewers"/>, and <see cref="CameraView.VesselPersistentId"/> and
         * <see cref="CameraView.VesselId"/>: the craft the kerbal is in as the camera shows it, 0 and Guid.Empty for
         * none. While the camera is given an instant earlier than the present, that is the craft the record has the
         * kerbal in at that instant, seated or on foot (on EVA, the EVA kerbal's own craft; in an external seat, the
         * craft of the seat), so it changes as the instant passes a boarding, a transfer or a departure; none when the
         * record does not reach that instant. Otherwise it is the craft the kerbal is in now, and none while the camera
         * is withheld (<see cref="LockOptions.WithholdUnordered"/>), since it then stands for no instant. VesselId is
         * Guid.Empty for a craft Kerbcast never saw. Nothing about parts, lens or aim is set.
         *
         * A kerbal camera is kept, with <see cref="ICommand.KeepHistory"/>, when its kerbal leaves the scene, goes on
         * EVA out of it or dies, and then has <see cref="CameraView.PartEndUt"/> set to the last instant its kerbal
         * was found in the scene; it is NaN for a live one. Kerbal cameras have 16 kept places of their own, apart
         * from <see cref="KeptCameras"/>' 16, dropped among themselves the same way, and are saved and brought back
         * with the history. A kept camera whose kerbal is in the scene again goes back to live. Added in API 1.6,
         * behind <see cref="ApiFeature.CrewStill"/>.
         * </summary>
         */
        IReadOnlyList<CameraView> CrewCameras();

        /**
         * <summary>
         * A part camera or command feed by flightId (see <see cref="CameraView.Kind"/>), null when there
         * is none. Kerbal cameras are not covered: see <see cref="CrewCameras"/>.
         * </summary>
         */
        CameraView View(uint flightId);

        /** <summary>Slews a part camera's field of view, clamped to its range. False for an unknown camera, a kept one (see <see cref="KeptCameras"/>), one without zoom, or a command feed, which zooms itself.</summary> */
        bool SetFov(uint flightId, double fov);

        /** <summary>Slews a part camera's pan, clamped to its range. False for an unknown camera, a kept one (see <see cref="KeptCameras"/>), a command feed, or one without pan.</summary> */
        bool SetPan(uint flightId, double yaw, double pitch);

        /**
         * <summary>
         * Points a part camera at <paramref name="target"/>, relative to its craft's centre of mass in
         * KSP's world axes (the frame of <see cref="CameraView.Position"/>). False for an unknown camera,
         * a kept one (see <see cref="KeptCameras"/>) or a command feed.
         * </summary>
         */
        bool AimAt(uint flightId, Vec3d target);

        /**
         * <summary>
         * Sets a part camera's auto-track at once; every browser sees it. Only cameras that both pan and
         * zoom track. False otherwise, for an unknown camera, a kept one (see <see cref="KeptCameras"/>) or a command feed.
         * </summary>
         */
        bool SetTrackMode(uint flightId, TrackMode mode);

        /** <summary>A camera's auto-track, None when unknown.</summary> */
        TrackMode GetTrackMode(uint flightId);

        /**
         * <summary>
         * The Vessel.id of a craft by persistentId, including a craft KSP no longer has: the map only
         * grows while one save is loaded.
         * </summary>
         */
        bool TryVessel(uint persistentId, out Guid vesselId);

        /**
         * <summary>
         * The persistentId of a craft by Vessel.id, the inverse of <see cref="TryVessel"/>, including a craft
         * KSP no longer has. After a renumber it is the craft's latest persistentId.
         * </summary>
         */
        bool TryPersistentId(Guid vesselId, out uint persistentId);

        ThrottleSettings Throttle { get; }
    }

    /**
     * <summary>
     * The command lock, command feed aims and the world model. Main thread only: every member throws
     * InvalidOperationException on another thread, so off-thread callers cache what they need here first.
     * </summary>
     */
    public interface ICommand
    {
        /**
         * <summary>
         * Takes the lock on every command feed in this scene for <paramref name="owner"/>. Every feed returns to its
         * default aim, a network a player saved to its saved watch. While held, only
         * the owner aims command feeds; every owner call is a heartbeat, and 5 s of real time without one
         * blanks every governed feed with <paramref name="silentText"/> (or Kerbcast's default), never the
         * truth. A call by the holder renews the lock and replaces its options and silence text with this call's, so
         * pass the same ones on every call: a renewal without <see cref="LockOptions.WithholdUnordered"/> turns it off.
         * NotRunning when Kerbcast is not running in this scene, as through a reference kept from an
         * earlier one. <see cref="KerbcastApi.LockLost"/> says when the lock goes without a release.
         * </summary>
         * <exception cref="ArgumentException"><paramref name="owner"/> is null or empty, or
         * <paramref name="owner"/> or <paramref name="silentText"/> contains a line break, '{', '}' or '//'
         * (both may be saved in Kerbcast's settings).</exception>
         */
        LockResult TakeLock(string owner, LockOptions options, string silentText = null);

        /** <summary>Releases the lock; every feed returns to truth and its default aim, a network a player saved to its saved watch. Ignored for anyone but the holder.</summary> */
        void ReleaseLock(string owner);

        /**
         * <summary>
         * Starts every scene locked for <paramref name="owner"/>, with WorldModelRequired, while
         * <paramref name="ownerAssembly"/> is loaded. The silence text and <see cref="LockOptions.WithholdUnordered"/> are
         * those of the owner's last <see cref="TakeLock"/>, so with that option every part camera starts black. Saved in
         * Kerbcast's settings until the owner or a player
         * clears it; it lapses when Kerbcast starts without that assembly. In a scene where the owner makes no
         * call (and attaches no world model) within 30 s of real time from its first frame, the reservation
         * lapses for that scene: the lock stays held and every governed feed stays blank, never the truth, but
         * browser clients may create and remove command cameras again, which are blank too. An owner call ends
         * the lapse. Only the player's in-game release returns a reserved scene to truth. The owner's later call
         * replaces the reservation.
         * Kerbcast checks that <paramref name="ownerAssembly"/> is the calling assembly.
         * </summary>
         * <exception cref="ArgumentException"><paramref name="owner"/> or <paramref name="ownerAssembly"/> is null
         * or empty or contains a line break, '{', '}' or '//', or <paramref name="ownerAssembly"/> is one that is always loaded (Kerbcast's own, the game's,
         * Unity's or the runtime's) or is not the calling assembly.</exception>
         * <exception cref="InvalidOperationException">Another owner holds the reservation.</exception>
         */
        void Reserve(string owner, string ownerAssembly);

        /**
         * <summary>
         * Clears <paramref name="owner"/>'s reservation, so the next scene starts unlocked. A lock already
         * held stays held. Ignored for anyone but the reservation's owner.
         * </summary>
         */
        void ClearReservation(string owner);

        /**
         * <summary>
         * How fast light travels in the picture, which sets the past instants feeds show and the live bound:
         * finite and positive, or null for no delay (no past instants, a live light time of 0). False, with nothing
         * changed, unless <paramref name="owner"/> holds the lock; the value lasts until the lock is
         * released or the scene changes, which includes switching to a craft outside the loaded scene.
         * </summary>
         * <exception cref="ArgumentOutOfRangeException">The speed is not finite, or not positive.</exception>
         */
        bool SetLightSpeed(string owner, double? metresPerSecond);

        /**
         * <summary>
         * Points a command feed, or returns it to its default craft with null. An aim that is taken stands from the
         * present game time, its framing margin with it: a feed showing an earlier instant (<see cref="SetShownTime"/>)
         * turns to it when its clock reaches that time. While the lock is held only its owner may aim, and the call is
         * a heartbeat. A network being played out after its removal takes none (<see cref="AimResult.NotCommandFeed"/>).
         * </summary>
         */
        AimResult SetAim(uint flightId, Aim aim, string owner);

        IReadOnlyList<CommandFeed> Feeds();

        /**
         * <summary>
         * Overrides a command feed's optics (see <see cref="OpticsSettings"/>), or returns it to Kerbcast's own
         * with null. While the lock is held only its owner may, and the call is a heartbeat; without the lock anyone
         * may. The values last until replaced, the lock is taken or released, or the scene changes. Check
         * <see cref="KerbcastApi.Supports"/> with <see cref="ApiFeature.Optics"/> first.
         * </summary>
         */
        OpticsResult SetOptics(uint flightId, OpticsSettings optics, string owner);

        /**
         * <summary>
         * Creates a camera network camera: one command feed that follows its craft through <paramref name="vantages"/>
         * and shows whichever has the clearest view, cutting between them (see <see cref="NetworkOptions"/> for when).
         * Each vantage has the lens it would have standing alone, and under a world model is scored only on what its
         * own site knows. <paramref name="name"/> names the feed ("Camera network" when null); its label, in every
         * frame, is the current vantage's. It aims by <paramref name="aim"/>, or at the default craft when null. The
         * feed appears in <see cref="Feeds"/> once a vantage resolves, normally on the next frame, and is dropped if
         * none has within 30 s. Like any created camera it lasts until destroyed or the scene ends, a revert or quickload
         * included, so a host makes it again in the next scene. There is no default list: the host passes every vantage. While the lock is held only
         * its owner may create one, and the call is a heartbeat; without the lock anyone may. Check
         * <see cref="KerbcastApi.Supports"/> with <see cref="ApiFeature.NetworkCameras"/> first.
         * </summary>
         */
        NetworkResult CreateNetworkCamera(IReadOnlyList<NetworkVantage> vantages, string name, Aim aim, NetworkOptions options,
            string owner, out uint flightId);

        /**
         * <summary>
         * Replaces a network camera's vantages, and its options unless <paramref name="options"/> is null. A vantage
         * kept in the list keeps its place; if the camera's current vantage is removed it cuts on its next pass. Only
         * the mod that made it may replace them, unless it was made under no name. Like an aim, a list stands from
         * the present game time, and a network showing an earlier instant changes to it when its clock reaches that. The
         * lock applies as for <see cref="CreateNetworkCamera"/>.
         * </summary>
         */
        NetworkResult SetNetworkVantages(uint flightId, IReadOnlyList<NetworkVantage> vantages, NetworkOptions options, string owner);

        /**
         * <summary>
         * Removes a network camera, built or not; its feed ends. Only the mod that made it may, unless it was made under
         * no name. The lock applies as for <see cref="CreateNetworkCamera"/>. One showing an earlier instant while
         * <see cref="KeepHistory"/> is asked for plays on (with <see cref="ApiFeature.CommandOrders"/>): it takes no
         * aim, list or second removal (NotCommandFeed), but stays in <see cref="Feeds"/> and keeps its clock until the
         * instant shown reaches the removal, KeepHistory's seconds have passed since, the clock is set to the present,
         * the lock is taken or released, or the scene changes. Then its feed ends. It never shows the present again.
         * A saved network the player deletes does the same.
         * </summary>
         */
        NetworkResult DestroyNetworkCamera(uint flightId, string owner);

        /** <summary>Every vantage of a network camera as its last pass scored them, in list order; empty when it is no network camera or not built yet.</summary> */
        IReadOnlyList<NetworkVantageStatus> NetworkStatus(uint flightId);

        /**
         * <summary>
         * Every ground station in the scene a command camera can stand at, once per node name, switched on or not, so
         * a host can build its own vantage list. Check <see cref="KerbcastApi.Supports"/> with
         * <see cref="ApiFeature.GroundStations"/> first.
         * </summary>
         */
        IReadOnlyList<GroundStationInfo> GroundStations();

        /**
         * <summary>
         * Whether a lens standing at <paramref name="vantage"/> could see a point at game time <paramref name="ut"/>:
         * the vantage, every body and the vantage's own skyline are placed at that one instant, and the line is tested
         * with the occlusion command cameras draw with. The point is the caller's, in the world model's state vector
         * frame (<see cref="WorldModelBuilder.StateVector"/>: about body <paramref name="bodyIndex"/>, z-up, KSP's fixed
         * inertial frame), with <paramref name="radiusM"/> letting a craft show over a skyline (NaN for a point). There is
         * no light time or delay in it: the caller picks the instant and the point. A craft vantage is placed on its
         * current orbit patch, as if nothing changed its course (no thrust, no change of sphere of influence), or carried
         * by its body when landed. A ground station the game has switched off answers Disabled. Known is false when the
         * vantage or the body cannot be placed, and whenever any part of the vantage's skyline the line needs is not
         * measured yet, so a Known answer is always whole. It is a read for the host alone: no lock applies,
         * nothing is shown to viewers and no camera uses it. Check <see cref="KerbcastApi.Supports"/> with
         * <see cref="ApiFeature.LineOfSight"/> first.
         * </summary>
         */
        LineOfSightResult LineOfSight(NetworkVantage vantage, double ut, int bodyIndex, Vec3d position, double radiusM = double.NaN);

        /**
         * <summary>
         * How fine a detail a command camera standing at <paramref name="vantage"/> could show now: its tightest zoom,
         * the frame it renders, and its lens when deep-space optics are drawn, by the rules a camera there would have.
         * For the blur toward one point, air included, read <see cref="LineOfSightResult.ResolutionRad"/>. A read for the
         * host alone: no lock applies and no camera uses it. Not Known for a null vantage or one that does not resolve.
         * Check <see cref="KerbcastApi.Supports"/> with <see cref="ApiFeature.VantageResolution"/> first.
         * </summary>
         */
        VantageResolution VantageResolution(NetworkVantage vantage);

        /**
         * <summary>
         * Tells a part camera which game instant to show, as a moving clock (see <see cref="Api.ShownTime"/>), drawn from
         * Kerbcast's own record of the past; frames say which instant they show. Null shows the present, which is not
         * the same as a camera never told anything under <see cref="LockOptions.WithholdUnordered"/>: that one is
         * black. A clock that reaches the present shows it as it is. An instant that cannot be drawn sends black with
         * the reason (<see cref="DrawableAt"/>), and nothing past its instant. Begin with <see cref="Api.ShownTime.Restart"/>:
         * a picture never goes back in time without it, so a camera that has already drawn the present, or any later
         * instant, under this lock freezes on its last frame until the clock passes that instant. A clock set twenty
         * minutes back without it is twenty minutes of frozen picture. <paramref name="flightId"/> is
         * <see cref="CameraView.FlightId"/>. A clock needs a light speed (<see cref="SetLightSpeed"/>): one given while
         * none is set is refused with <see cref="ShownTimeResult.NoLightSpeed"/>, and if the speed is cleared later the
         * clocks stay but every earlier instant is black with <see cref="UndrawnReason.NoLightSpeed"/>. Both clear together
         * when the lock is released or the scene changes, so set the speed first in each. Switching to a craft outside
         * the loaded scene reloads the flight scene, so it counts as a scene change. A clock is the camera's, not a
         * viewer's: every viewer of the camera is sent the one instant it shows, so where viewers need different instants,
         * show the latest of them and let each hold frames back by their stamps. Only the lock's holder may call it, and
         * the call is a heartbeat, but the clocks run on if the holder goes silent. They last until replaced, the lock is
         * taken or released, or the scene changes, and outlive the camera: one rebuilt under the same id carries on where
         * it was. Check
         * <see cref="KerbcastApi.Supports"/> with <see cref="ApiFeature.ShownTime"/> first.
         *
         * A kerbal camera (<see cref="ICameras.CrewCameras"/>, the same flight id the feeds list it under) takes a clock
         * too where <see cref="ApiFeature.CrewStill"/> is supported. For an instant its kerbal sat in a seat of any recorded craft
         * it shows a still portrait of the kerbal alone against a plain dark background, whatever became of the kerbal
         * after; its frames are marked as a still rather than a moving picture and are sent a few times a second. Each
         * frame of a kerbal camera also carries where its kerbal is at the instant it shows (seat or EVA), from the
         * record for an earlier instant. For an
         * instant the kerbal sat in no seat, EVA included, it is black with <see cref="UndrawnReason.NotSeated"/>. A
         * portrait is taken while the kerbal sits in the craft the player flies, once per look (suit, helmet), and the
         * one shown for an instant is the latest taken at or before it; before the first there is none. With
         * <see cref="KeepHistory"/> a kerbal camera stays listed and served after its kerbal leaves the scene, goes out
         * or dies, for KeepHistory's seconds and through scene changes; given no instant it then shows what the record
         * says of the present. A clock that reaches the present shows the live portrait again.
         *
         * A command feed, camera networks included, takes a clock too where <see cref="ApiFeature.CommandShownTime"/> is
         * supported. It then aims, zooms and chooses its vantage as it would have at that instant: a network's vantage is
         * chosen afresh for the instant by the usual rule, a vantage on a craft stands where the record has the craft, and
         * under a world model the aim reads the snapshot the feeds read at that instant. With
         * <see cref="ApiFeature.CommandOrders"/> it follows the aim, and a network the vantages and options, that stood
         * at the instant, and turns to the next when the clock reaches the time that was given; before the first one
         * given it follows that one. Orders are kept as far back as the record reaches, up to 16384 aims and as many
         * lists for each camera; an instant before the oldest of a longer run is black with
         * <see cref="UndrawnReason.NoRecord"/>. They last through scene changes for the
         * default camera and saved networks, and are not kept with the game: after a restart the first order is the one
         * standing then. Going back in game time forgets what was ordered after. With no world model, an earlier aim
         * at a craft that has since been recovered or destroyed shows no craft. With no world model, an earlier aim at
         * a craft that has since docked shows the place of the craft it joined. The view eases from one instant
         * to the next as it does in the present, and starts afresh, as on a cut, after a restart or a jump in the instant.
         * Frames carry the instant and the site they were seen from; they carry no anchors, whose places are the
         * present's. An instant whose world model or lens was not kept is black with <see cref="UndrawnReason.NoRecord"/>.
         * </summary>
         */
        ShownTimeResult SetShownTime(uint flightId, ShownTime shown, string owner);

        /**
         * <summary>
         * Whether a part camera could show the instant <paramref name="ut"/> now, and if not, why: the rules its
         * frames are drawn by. A read with no effect on any camera; no lock applies. An instant after a kept camera's
         * <see cref="CameraView.PartEndUt"/> reads as <see cref="UndrawnReason.PartAbsent"/>, the present included; any
         * other instant not before the present reads as None. So does one near a body whose ground is still being built,
         * which only starts once a viewer
         * watches the camera with a clock set: its first frames can be black with
         * <see cref="UndrawnReason.NearTerrain"/> for some seconds. Once the camera has drawn an instant, ground still
         * being built for a later one, up to 5 s of game time later and with no restart between, sends that last picture
         * again under its own stamp instead of black; a pause holds it for as long as it lasts. Check <see cref="KerbcastApi.Supports"/> with <see cref="ApiFeature.ShownTime"/> first.
         * For a kerbal camera, where <see cref="ApiFeature.CrewStill"/> is supported: None when its kerbal sat in a seat
         * then and a portrait can be shown, otherwise <see cref="UndrawnReason.NotSeated"/>,
         * <see cref="UndrawnReason.NoStill"/>, <see cref="UndrawnReason.NoRecord"/> or
         * <see cref="UndrawnReason.NoLightSpeed"/>. The answer holds for now only: NoStill turns to None once a portrait
         * taken at or before that instant is kept, so for a past instant it rarely does, and a later instant can give
         * another reason.
         * For a command feed, where <see cref="ApiFeature.CommandShownTime"/> is supported: None for the present and for
         * an instant it could show, otherwise <see cref="UndrawnReason.NoLightSpeed"/> or
         * <see cref="UndrawnReason.NoRecord"/>, when the light history, its kept aims or lists, the world model as it was
         * read then, or the place of the craft its lens rides does not reach that instant. A network answers for the vantage it stands at now.
         * </summary>
         */
        UndrawnReason DrawableAt(uint flightId, double ut);

        /**
         * <summary>
         * Asks Kerbcast to record <paramref name="seconds"/> of game time further back than it would by itself, ahead
         * of needing it; its memory cap still applies, and while it lasts the save file may carry up to 32 MB of history
         * where it otherwise carries 4 MB. What it keeps by itself is about the time light takes to cross the planetary
         * system, so the record reaches past <paramref name="seconds"/>; but a part camera stays listed
         * (<see cref="ICameras.KeptCameras"/>, at most 16) for <paramref name="seconds"/> alone after its part is gone, so
         * pass the whole of the furthest you will ask a camera to look back, not only the part beyond Kerbcast's own. The
         * memory cap can shorten the record with no other sign than <see cref="UndrawnReason.NoRecord"/> from
         * <see cref="DrawableAt"/>. False, with nothing changed, unless
         * <paramref name="owner"/> holds the lock and the number is finite and not negative. It is a heartbeat, and
         * lasts through a scene change until <c>KeepHistory(0, owner)</c>, which needs no lock, or
         * <paramref name="owner"/>'s reservation is cleared, another owner takes the lock, or a different game loads.
         * It is not saved: after a load the save's history, and the kept cameras saved with it, are kept whole until
         * the next call that returns true, or for 30 s of real time in a scene, so call it again soon after a load.
         * Check <see cref="KerbcastApi.Supports"/> with <see cref="ApiFeature.ShownTime"/> first.
         * </summary>
         */
        bool KeepHistory(double seconds, string owner);

        /** <summary>Every craft a command feed could watch, empty when it is not a command feed.</summary> */
        IReadOnlyList<CommandTarget> Targets(uint flightId);

        /** <summary>The publisher for <paramref name="owner"/>'s world model, null unless <paramref name="owner"/> holds the lock in this scene.</summary> */
        IWorldModelPublisher AttachWorldModel(string owner);
    }

    /**
     * <summary>
     * Publishes a world model. Safe on any thread. Disposing fails closed: governed feeds read every craft
     * as unknown until the lock is released or <see cref="Detach"/> returns to truth.
     * </summary>
     */
    public interface IWorldModelPublisher : IDisposable
    {
        /**
         * <summary>
         * A builder for one snapshot. The sequence rises with every publish; an epoch lower than the last
         * accepted one in this lock tenure is refused.
         * </summary>
         */
        WorldModelBuilder Begin(long sequence, long epoch, double knowledgeUt);

        /** <summary>Copies the builder into Kerbcast and invalidates it, whatever the result.</summary> */
        PublishResult Publish(WorldModelBuilder builder, out string error);

        /** <summary>Returns an unfinished builder.</summary> */
        void Abandon(WorldModelBuilder builder);

        /** <summary>Stops publishing; with <paramref name="returnToTruth"/>, governed feeds show the truth again while the lock stays held.</summary> */
        void Detach(bool returnToTruth);

        long LastAcceptedSequence { get; }
        bool Attached { get; }
    }
}
