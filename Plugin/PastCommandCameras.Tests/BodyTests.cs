using System;
using System.IO;
using System.Runtime.CompilerServices;
using Kerbcast;

static partial class Program
{
    /* The Sun, Kerbin and the Mun by stock's own sizes, on circles in the present world's axes: 0, 1 and 2. */
    struct Circles : IBodyTree
    {
        public bool Broken;

        public bool TryParent(int body, out int parent)
        {
            parent = body - 1;
            return body > 0;
        }

        public bool TryOffset(int body, double ut, out DVec3 offset)
        {
            double radius = body == 2 ? 1.2e7 : 13599840256, period = body == 2 ? 138984.4 : 9203544.6;
            double a = 0.7 * body + 2 * Math.PI / period * ut;
            offset = new DVec3(radius * Math.Cos(a), 0, radius * Math.Sin(a));
            return !Broken;
        }
    }

    const double C = 299792458, KerbinRadius = 600000, MunRadius = 200000;
    static readonly DVec3 KerbinSpin = new DVec3(0, -2 * Math.PI / 21549.425, 0);

    static double Degrees(DVec3 a, DVec3 b) => CommandCameraMath.AngleBetween(a, b) * 180 / Math.PI;

    /* KSC's lens shows 40 s before the present, with Kerbin anywhere in the world. */
    static void BodyTests()
    {
        const double now = 50000, ut = now - 40;
        var tree = new Circles();
        var kerbin = new DVec3(3e4, -2e3, 7e3);
        var turn = PastLens.BodyTurn(KerbinSpin, now, ut);
        tree.TryOffset(2, ut, out var munThen);
        tree.TryOffset(2, now, out var munNow);

        Check(PastLens.BodyCentre(ref tree, 1, 1, kerbin, turn, ut, ut, out var at) && at.Equals(kerbin), "bodies: the lens's own body stays where it stands now");
        Check(PastLens.BodyCentre(ref tree, 2, 1, kerbin, turn, ut, ut, out var mun) && (mun - (kerbin + turn.Rotate(munThen))).Magnitude < 1e-3,
            "bodies: the Mun stands where it was about Kerbin then, turned with the picture");
        var lens = kerbin + new DVec3(KerbinRadius, 0, 0);
        double off = Degrees(munThen, munNow);
        Check(off > 0.09 && off < 0.12 && Degrees(mun - lens, kerbin + turn.Rotate(munNow) - lens) > 0.09, $"bodies: which is {off:F3} deg from where it is now, in a field of 1.2");

        double left = ut - 1.2e7 / C;
        Check(PastLens.BodyCentre(ref tree, 2, 1, kerbin, turn, ut, left, out var seen), "bodies: it can be placed at the instant its light left");
        tree.TryOffset(2, left, out var munLeft);
        Check((seen - (kerbin + turn.Rotate(munLeft))).Magnitude < 1e-3 && (seen - mun).Magnitude > 20, "bodies: earlier than the instant shown by the light time");

        /* The Sun from Kerbin is the picture's own (AncestorCentres). */
        var centres = new DVec3[3];
        PastLens.AncestorCentres(ref tree, 1, kerbin, turn, ut, centres, new bool[3]);
        Check(PastLens.BodyCentre(ref tree, 0, 1, kerbin, turn, ut, ut, out var sun) && (sun - centres[0]).Magnitude < 1e-2, "bodies: the Sun stands where the picture draws it");
        PastLens.AncestorCentres(ref tree, 2, kerbin, turn, ut, centres, new bool[3]);
        Check(PastLens.BodyCentre(ref tree, 1, 2, kerbin, turn, ut, ut, out var planet) && (planet - centres[1]).Magnitude < 1e-3, "bodies: from a lens at the Mun, so does Kerbin");

        /* A craft 250 km from the Mun's centre, its place about the Mun as known at `ut`. */
        var about = new DVec3(1.5e5, 4e4, -1.95e5);
        var craft = mun + turn.Rotate(about);
        Check(Near((craft - mun).Magnitude, about.Magnitude, 1e-3) && (turn.Conjugate.Rotate(craft - mun) - about).Magnitude < 1e-3,
            "craft near another body: it keeps its place about that body");
        var stale = kerbin + turn.Rotate(munNow) + turn.Rotate(about);
        Check((stale - craft).Magnitude > 20000, "craft near another body: placed about the body as it is now it would be over 20 km out");

        /* Behind the Mun's limb then; the Mun as it is now would leave it in sight. */
        var along = (mun - lens).Normalized;
        var moved = (kerbin + turn.Rotate(munNow) - mun);
        var side = (moved - along * DVec3.Dot(moved, along)).Normalized * -1;
        var behind = mun + along * 3e5 + side * (MunRadius - 5000);
        Check(!CommandCameraMath.SegmentClearOfSphere(lens, behind, mun, MunRadius), "occlusion: the Mun hides a craft behind its limb at the instant shown");
        Check(CommandCameraMath.SegmentClearOfSphere(lens, behind, kerbin + turn.Rotate(munNow), MunRadius), "occlusion: where the Mun is now it would not");

        var toSun = (sun - mun).Normalized;
        var across = new DVec3(-toSun.Z, 0, toSun.X);
        if (DVec3.Dot(across, moved) > 0) across = across * -1;
        var shaded = mun - toSun * 3e5 + across * (MunRadius - 2000);
        Check(!CommandCameraMath.SegmentClearOfSphere(shaded, sun, mun, MunRadius)
            && CommandCameraMath.SegmentClearOfSphere(shaded, sun, kerbin + turn.Rotate(munNow), MunRadius), "eclipse: the Mun's shadow falls where it fell then");

        /* The Sun over KSC: the elevation is what it was then, a body turn from the present's. */
        var up = new DVec3(1, 0, 0);
        tree.TryOffset(1, ut, out var kerbinThen);
        double then = Degrees(turn.Conjugate.Rotate(up), kerbinThen * -1), drawn = Degrees(up, sun - kerbin);
        Check(Near(then, drawn, 1e-6) && Near(Math.Abs(drawn - Degrees(up, kerbinThen * -1)), 40 * 360 / 21549.425, 1e-3), "sky: a ground station has the Sun at the height it stood at then");

        var munSpin = new DVec3(0, -2 * Math.PI / 138984.4, 0);
        var spun = PastLens.BodySpun(turn, munSpin, -40);
        var mark = new DVec3(0, 0, MunRadius);
        var was = DQuat.FromRotationVector(munSpin * -40).Rotate(mark);
        Check((CommandCameraMath.CarriedByBody(mark, mun, spun, 1) - (mun + turn.Rotate(was))).Magnitude < 1e-3, "spin: a point on the Mun's ground is where that ground was, turned with the picture");
        Check((CommandCameraMath.ToBodyFrameNow(CommandCameraMath.CarriedByBody(mark, mun, spun, 1), mun, kerbin, spun, 1) - (kerbin + mark)).Magnitude < 1e-3, "spin: and is read back to the same ground");
        Check(PastLens.BodySpun(turn, KerbinSpin, -40).Magnitude < 1e-12, "spin: the lens's own body is not turned at all");

        tree.Broken = true;
        Check(!PastLens.BodyCentre(ref tree, 2, 1, kerbin, turn, ut, ut, out _), "bodies: one that cannot be read has no place, never the present's");
        WiringTests();
    }

    /* The rig, the network and the star camera need Unity, so what they ask is read from the source. */
    static void WiringTests([CallerFilePath] string here = null)
    {
        string dir = Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast");
        string Read(string file) => File.ReadAllText(Path.Combine(dir, file));
        string rig = Read("CommandCameraRig.cs"), network = Read("CommandCameraNetwork.cs");
        Check(rig.Contains("bool aimDrawn = Shown ||") && rig.Contains("var sunPos = CentreAt(sun, _shownUt);"), "wiring: a rig's sight line and sunlight read the bodies the picture draws");
        Check(network.Contains("FindOccluderThen(then, station, target") && network.Contains("InPicture(then, fix, ut)") && network.Contains("then.TryCentre(sun, ut"),
            "wiring: a network scores every vantage by the bodies, the craft and the Sun of the instant");
        Check(Read("KerbcastCamera.cs").Contains("_galaxyRot?.Pose(default, ToUnity(Picture.PastBodyTurn.Conjugate) * _nearCam.transform.rotation);"),
            "wiring: the stars are turned back from the picture's turn");
        Check(Read("PicturePass.cs").Contains("(!lens.Past || (lens.InScene && b == lens.Body)) && TerrainLocal"), "wiring: only the lens's own body is left where it is now");
    }
}
