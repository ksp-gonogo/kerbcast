namespace Kerbcast.Api
{
    /** <summary>The command lock went from its holder without the holder releasing it. Immutable.</summary> */
    public sealed class LockLostEvent
    {
        public LockLostEvent(string owner, LockLossReason reason)
        {
            Owner = owner;
            Reason = reason;
        }

        /** <summary>The owner that held the lock.</summary> */
        public string Owner { get; }

        public LockLossReason Reason { get; }

        public override string ToString() => $"{Owner} lost the command lock: {Reason}";
    }

    /** <summary>One command feed as it was when the list was taken.</summary> */
    public sealed class CommandFeed
    {
        public uint FlightId { get; set; }
        public string DisplayName { get; set; }

        /**
         * <summary>
         * Stable name of the place the lens stands, unchanged when its craft docks. On a camera network camera
         * (<see cref="Network"/>) it names the vantage the camera shows now, and changes on every cut: key a
         * network camera by its FlightId.
         * </summary>
         */
        public string SiteKey { get; set; }
        public SiteKind SiteKind { get; set; }

        /** <summary>For a vessel site, the craft the lens rides now; zero otherwise.</summary> */
        public uint VantagePersistentId { get; set; }

        /** <summary>The world-model scope the site is bound to, null when unbound.</summary> */
        public string Scope { get; set; }

        /**
         * <summary>
         * The craft the feed has a subject for, zero for none. It is also 0 while the site on air does not know the
         * craft the aim names: <see cref="ChosenPersistentId"/> names that one.
         * </summary>
         */
        public uint SubjectPersistentId { get; set; }

        /**
         * <summary>
         * The craft the aim last set names, whether or not any site knows it, following docking as the aim does.
         * Zero with no aim or an aim that names no craft. On a feed showing an earlier instant this is still the last
         * aim's, though the picture follows the one that stood then. Added in API 1.7, with <see cref="ApiFeature.ChosenCraft"/>.
         * </summary>
         */
        public uint ChosenPersistentId { get; set; }

        /** <summary>Whether a client or a mod created the feed, rather than settings.</summary> */
        public bool Created { get; set; }

        /** <summary>A camera network camera, which moves between vantages (see <see cref="ICommand.NetworkStatus"/>). Added in API 1.5.</summary> */
        public bool Network { get; set; }

        /**
         * <summary>
         * A network a player saved with the game. <see cref="Network"/> and <see cref="Created"/> are true too, but
         * <see cref="ICommand.SetNetworkVantages"/> and <see cref="ICommand.DestroyNetworkCamera"/> answer NotCommandFeed
         * for it; aim works under the lock rules. Added in API 1.5.
         * </summary>
         */
        public bool Saved { get; set; }

        /**
         * <summary>
         * The feed has no aim of its own, so it watches the craft Kerbcast picks by default: the active vessel in
         * flight, the latest launched craft in the Space Center. An aim set by <see cref="ICommand.SetAim"/> or at
         * creation, the active vessel's included, makes it false until the aim is cleared. Added in API 1.5.
         * </summary>
         */
        public bool FollowsActiveVessel { get; set; }
    }

    /**
     * <summary>
     * A command feed's optics, for <see cref="ICommand.SetOptics"/>: how blurred the far planets and craft it
     * sees are. NaN, the default for every value, keeps Kerbcast's own for it (from the player's settings and
     * the Tracking Station level). Blur is the full width at half maximum, in arcseconds. The player's
     * DeepSpaceOptics setting, on by default, turns the effect on; while the player has it off, or the game cannot draw
     * it, these values are kept but change nothing.
     * </summary>
     */
    public sealed class OpticsSettings
    {
        /** <summary>The lens's own blur. 0 is a perfect lens; a bigger value is a smaller or worse lens.</summary> */
        public double ResolutionArcsec { get; set; } = double.NaN;

        /**
         * <summary>
         * Blur from the air looking straight up at sea level on Kerbin; 0 turns it off. It scales with the air at
         * the lens (none in space) and grows towards the horizon.
         * </summary>
         */
        public double SeeingArcsec { get; set; } = double.NaN;

        /** <summary>How fast the air's blur grows towards the horizon: it is multiplied by airmass to this power.</summary> */
        public double SeeingAirmassPower { get; set; } = double.NaN;

        /** <summary>From 0, where a blurred object keeps its light strictly and a far planet goes dim, to 1, where it keeps its surface brightness.</summary> */
        public double BrightnessHold { get; set; } = double.NaN;

        /** <summary>How strongly a daylit sky at the lens washes out faint things; 0 for none.</summary> */
        public double DaySkyStrength { get; set; } = double.NaN;

        public override string ToString() =>
            $"Optics(resolution={ResolutionArcsec}, seeing={SeeingArcsec}, airmassPower={SeeingAirmassPower}, hold={BrightnessHold}, daySky={DaySkyStrength})";
    }

    /**
     * <summary>
     * Which game instant a part camera shows, as a moving clock: at game time <c>now</c> the camera shows the lowest
     * of <c>ShownUt + Rate * (now - AtUt)</c>, <see cref="NotAfterUt"/> and <c>now</c> itself. See
     * <see cref="ICommand.SetShownTime"/>. Added in API 1.6.
     * </summary>
     */
    public sealed class ShownTime
    {
        /** <summary>The game time (UT) at which the camera shows <see cref="ShownUt"/>.</summary> */
        public double AtUt { get; set; }

        /** <summary>The instant (UT) shown at <see cref="AtUt"/>.</summary> */
        public double ShownUt { get; set; }

        /** <summary>Shown seconds per game second, 0 or more: 1 plays at normal speed, 0 holds one instant.</summary> */
        public double Rate { get; set; } = 1;

        /** <summary>The latest instant (UT) this clock may reach, where it stops. Positive infinity, the default, for none.</summary> */
        public double NotAfterUt { get; set; } = double.PositiveInfinity;

        /**
         * <summary>
         * Lets the picture jump back in time, once for each call that sets it, and counts a restart in every frame's
         * metadata so a viewer knows the jump was meant. Set it on the first call for a camera that has been drawing
         * the present. Without it a camera never goes back: it sends no new frame, however long that takes, until this
         * clock passes the last instant it drew.
         * </summary>
         */
        public bool Restart { get; set; }

        /**
         * <summary>
         * On a camera network, the vantage to show from until the shown instant reaches <see cref="SiteUntilUt"/>,
         * by its site key (<see cref="NetworkVantageStatus.SiteKey"/>); null, the default, for the network's own
         * choice. Use it when a clock steps back to an instant the network showed from another vantage than the one it
         * would pick there afresh. It is dropped early, and the usual choice applies, once that vantage is not in the
         * list or cannot see the craft at the instant shown. No minimum hold follows it. Sending the same site and
         * instant again without <see cref="Restart"/> changes nothing, so one already over stays over; a clock without
         * them ends it. Any other camera ignores it. Added in API 1.8, with <see cref="ApiFeature.CommandOrders"/>.
         * </summary>
         */
        public string SiteKey { get; set; }

        /** <summary>The shown instant (UT), not the game time, at which <see cref="SiteKey"/> ends. It must be a number when a site is given. Added in API 1.8.</summary> */
        public double SiteUntilUt { get; set; } = double.NaN;

        public override string ToString() =>
            $"ShownTime({ShownUt} at {AtUt}, rate={Rate}, notAfter={NotAfterUt}{(Restart ? ", restart" : "")}"
            + $"{(string.IsNullOrEmpty(SiteKey) ? "" : $", from {SiteKey} until {SiteUntilUt}")})";
    }

    /** <summary>One craft a command feed could watch.</summary> */
    public sealed class CommandTarget
    {
        public uint PersistentId { get; set; }
        public string Name { get; set; }

        /** <summary>KSP's VesselType name ("Ship", "Probe", "Debris"), or the world model's kind for a craft KSP no longer has.</summary> */
        public string Kind { get; set; }

        /** <summary>Metres from the site, NaN when the craft is not positioned.</summary> */
        public double RangeM { get; set; }

        /** <summary>"ok", or why the feed may not watch it ("tooFar", "notPositioned", "refused", "stale", "tooUncertain", ...). New codes may appear.</summary> */
        public string Eligibility { get; set; }
        public string EligibilityText { get; set; }

        /** <summary>The world model's own refusal, when Eligibility is "refused".</summary> */
        public string RefusalCode { get; set; }
        public string RefusalText { get; set; }

        /** <summary>The game time the entry describes.</summary> */
        public double Ut { get; set; }
    }

    /**
     * <summary>
     * Where a command feed points. Bodies are KSP's flightGlobalsIndex and vectors are body-relative, z-up, in KSP's
     * fixed inertial frame, as <see cref="WorldModelBuilder.StateVector"/> takes them. The feed zooms itself: a Vessel,
     * Orbit or PositionAt aim frames its subject, a Surface aim frames its margin about the point (the widest view
     * without one) and a Direction aim opens to the widest view.
     * </summary>
     */
    public sealed class Aim
    {
        public AimKind Kind { get; }
        public uint SubjectPersistentId { get; }
        public int BodyIndex { get; }
        public double FramingMarginM { get; }

        /** <summary>Accept a subject whose uncertainty is wider than the view could frame: a deliberate search of a region. Only a Vessel aim is judged for uncertainty, so on any other kind it changes nothing.</summary> */
        public bool AllowUncertain { get; }

        public double Inclination { get; }
        public double Eccentricity { get; }
        public double SemiMajorAxis { get; }
        public double Lan { get; }
        public double ArgumentOfPeriapsis { get; }
        public double MeanAnomalyAtEpoch { get; }
        public double Epoch { get; }

        public double Latitude { get; }
        public double Longitude { get; }
        public double Altitude { get; }

        public double Ut { get; }
        public Vec3d Position { get; }
        public Vec3d Velocity { get; }

        /** <summary>Degrees from north and above the horizon at the lens.</summary> */
        public double Azimuth { get; }
        public double Elevation { get; }

        Aim(AimKind kind, uint subject, int body, double margin, bool allowUncertain,
            double inc = 0, double e = 0, double sma = 0, double lan = 0, double argPe = 0, double mna = 0, double epoch = 0,
            double lat = 0, double lon = 0, double alt = 0,
            double ut = 0, Vec3d position = default, Vec3d velocity = default,
            double azimuth = 0, double elevation = 0)
        {
            Kind = kind;
            SubjectPersistentId = subject;
            BodyIndex = body;
            FramingMarginM = margin;
            AllowUncertain = allowUncertain;
            Inclination = inc;
            Eccentricity = e;
            SemiMajorAxis = sma;
            Lan = lan;
            ArgumentOfPeriapsis = argPe;
            MeanAnomalyAtEpoch = mna;
            Epoch = epoch;
            Latitude = lat;
            Longitude = lon;
            Altitude = alt;
            Ut = ut;
            Position = position;
            Velocity = velocity;
            Azimuth = azimuth;
            Elevation = elevation;
        }

        public static Aim Vessel(uint persistentId, double framingMarginM = 0, bool allowUncertain = false) =>
            new Aim(AimKind.Vessel, persistentId, -1, framingMarginM, allowUncertain);

        /**
         * <summary>
         * KSP's Orbit elements at <paramref name="epoch"/>: inclination, longitude of the ascending node and
         * argument of periapsis in degrees, semi-major axis in metres, mean anomaly at epoch in radians,
         * epoch in seconds, as KSP's Orbit constructor takes them.
         * </summary>
         */
        public static Aim Orbit(int bodyIndex, double inclination, double eccentricity, double semiMajorAxis, double lan,
            double argumentOfPeriapsis, double meanAnomalyAtEpoch, double epoch, uint subjectPersistentId = 0,
            double framingMarginM = 0, bool allowUncertain = false) =>
            new Aim(AimKind.Orbit, subjectPersistentId, bodyIndex, framingMarginM, allowUncertain,
                inc: inclination, e: eccentricity, sma: semiMajorAxis, lan: lan, argPe: argumentOfPeriapsis,
                mna: meanAnomalyAtEpoch, epoch: epoch);

        public static Aim Surface(int bodyIndex, double latitude, double longitude, double altitude, double framingMarginM = 0) =>
            new Aim(AimKind.Surface, 0, bodyIndex, framingMarginM, false, lat: latitude, lon: longitude, alt: altitude);

        /** <summary>A ballistic state at <paramref name="ut"/>, propagated under the body's gravity with no thrust.</summary> */
        public static Aim PositionAt(int bodyIndex, double ut, Vec3d position, Vec3d velocity, uint subjectPersistentId = 0,
            double framingMarginM = 0, bool allowUncertain = false) =>
            new Aim(AimKind.PositionAt, subjectPersistentId, bodyIndex, framingMarginM, allowUncertain,
                ut: ut, position: position, velocity: velocity);

        public static Aim Direction(double azimuth, double elevation, double framingMarginM = 0) =>
            new Aim(AimKind.Direction, 0, -1, framingMarginM, false, azimuth: azimuth, elevation: elevation);

        public override string ToString()
        {
            switch (Kind)
            {
                case AimKind.Vessel: return AllowUncertain ? $"Vessel({SubjectPersistentId}, allowUncertain)" : $"Vessel({SubjectPersistentId})";
                case AimKind.Orbit: return $"Orbit(body {BodyIndex}, sma {SemiMajorAxis}, e {Eccentricity})";
                case AimKind.Surface: return $"Surface(body {BodyIndex}, {Latitude}, {Longitude}, {Altitude})";
                case AimKind.PositionAt: return $"PositionAt(body {BodyIndex}, ut {Ut})";
                default: return $"Direction({Azimuth}, {Elevation})";
            }
        }
    }
}
