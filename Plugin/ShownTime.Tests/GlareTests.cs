using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Kerbcast;

static partial class Program
{
    /*
     * Unity draws every flare in every camera with a FlareLayer, reads a
     * flare's brightness and direction once a frame, and fades a flare in
     * afresh in every camera when it is switched on. So Kerbcast never
     * switches, darkens or copies stock's flare, and hides the glare from one
     * render by that camera's own FlareLayer alone.
     */
    static void GlareSourceTests([CallerFilePath] string here = null)
    {
        string dir = Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast");
        string lens = File.ReadAllText(Path.Combine(dir, "SunFlareForLens.cs"));
        string camera = File.ReadAllText(Path.Combine(dir, "KerbcastCamera.cs"));
        Check(!Regex.IsMatch(lens, @"\.(enabled|brightness)\s*=") && !lens.Contains("SunlightEnabled("),
            "glare: nothing switches stock's flare on or off or sets its brightness");
        Check(!File.Exists(Path.Combine(dir, "PastSunGlare.cs")) && !Regex.IsMatch(camera + lens, @"AddComponent<LensFlare>|Instantiate\("),
            "glare: no second flare, which the game's own camera would draw too");
        string begin = Between(lens, "public static bool Begin(", "\n        }\n");
        Check(begin.Contains("return glare;") && begin.Contains("if (past) glare = PastGlare(") && begin.Contains("else if (flare != null) PlaceFlare("),
            "glare: Begin says whether the render may show a flare, and a recorded instant leaves stock's flare where it is");
        Check(Between(lens, "private static bool PastGlare(", "\n        }\n").Contains("PastGlareRules.Shows(glareWas,"),
            "glare: a recorded instant shows stock's glare by the overlap rule, from that camera's last answer");
        string rotator = Between(camera, "internal sealed class LayerCamRotator", "\n    }\n");
        Check(rotator.Contains("_glare = SunFlareForLens.Begin(") && rotator.Contains("ShowFlares(_glare);") && Between(rotator, "private void ShowFlares(", "\n        }\n").Contains("_flare.enabled = on"),
            "glare: a render that shows no glare turns off its own FlareLayer, and nothing else");
    }

    /* A recorded instant shows stock's glare, which stands where the Sun is now, only while it lands on the disc drawn where the Sun was. */
    static void GlareOverlapTests()
    {
        const double SunR = 261600000, KerbinAu = 13599840256, EelooAu = 90118820000;
        double kerbin = PastGlareRules.DiscRadiusDeg(SunR, KerbinAu), eeloo = PastGlareRules.DiscRadiusDeg(SunR, EelooAu);
        Check(Math.Abs(kerbin - 1.102) < 0.002 && Math.Abs(eeloo - 0.1663) < 0.001, $"glare overlap: the Sun's disc from Kerbin is {kerbin:F3} deg in radius, from Eeloo {eeloo:F4}");
        Check(PastGlareRules.DiscRadiusDeg(SunR, SunR / 2) == 90 && PastGlareRules.DiscRadiusDeg(0, KerbinAu) == 90, "glare overlap: from inside the Sun, or with no Sun, the disc fills the view");

        Check(PastGlareRules.Shows(false, 0.15, kerbin), "glare overlap: landed, the present Sun is a fraction of a degree off the disc: glare shown (B1)");
        Check(!PastGlareRules.Shows(true, 6.265, kerbin), "glare overlap: in orbit 6.3 deg off it: no glare, though one was shown before (B2)");
        double on = kerbin * (1 + PastGlareRules.MarginShare), off = on + kerbin * PastGlareRules.HoldShare;
        Check(PastGlareRules.Shows(false, on - 1e-6, kerbin) && !PastGlareRules.Shows(false, on + 1e-6, kerbin), $"glare overlap: it comes on within {on:F3} deg, the disc's radius and a quarter");
        Check(PastGlareRules.Shows(true, off - 1e-6, kerbin) && !PastGlareRules.Shows(true, off + 1e-6, kerbin), $"glare overlap: and once on goes only past {off:F3} deg");

        /* An instant held still in an 80 km orbit: the present Sun drifts off it by about 1 deg a minute, wobbling a little each frame. */
        bool shown = true;
        int changes = 0;
        for (int frame = 0; frame < 60 * 180; frame++)
        {
            double t = frame / 60.0;
            double offset = t / 58.0 + 0.02 * Math.Sin(frame * 1.7);
            bool now = PastGlareRules.Shows(shown, offset, kerbin);
            if (now != shown) changes++;
            shown = now;
        }
        Check(changes == 1 && !shown, $"glare overlap: drifting past the limit with a wobble of 0.02 deg goes off once, without flicker ({changes} changes)");
        Check(!PastGlareRules.Shows(true, double.NaN, kerbin) && !PastGlareRules.Shows(true, 0, double.NaN), "glare overlap: nothing to measure, no glare");
        Check(PastGlareRules.Shows(false, 0.2, eeloo) && !PastGlareRules.Shows(false, 0.3, eeloo), "glare overlap: from Eeloo the small disc gives a tight limit");
    }
}
