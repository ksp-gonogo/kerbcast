using System;
using System.Linq;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

const float Always = float.PositiveInfinity;
PastSiteNode Plain(bool active = true, bool direct = false) => new PastSiteNode { Active = active, Range = Always, DirectChild = direct };
PastSiteNode Object(float range, bool active, bool direct = false) => new PastSiteNode { Active = active, DistanceObject = true, Range = range, DirectChild = direct };
PastSiteNode Renderers(float range, bool active = true) => new PastSiteNode { Active = active, DistanceRenderers = true, Range = range };
bool Shown(bool enabled, bool heldOff, out float range, params PastSiteNode[] chain) => PastSiteCull.Shown(enabled, chain, chain.Length, heldOff, out range);

/* A building as the game shows it now. */
Check(Shown(true, false, out float r, Plain(), Plain(direct: true)) && float.IsPositiveInfinity(r), "a plain building shows at any distance");
Check(!Shown(false, false, out _, Plain(), Plain(direct: true)), "a renderer switched off for its own reasons stays off");
Check(!Shown(true, false, out _, Plain(), Plain(false), Plain(direct: true)), "a wreck's whole model, switched off, stays off");
Check(Shown(true, false, out _, Plain(), Plain(true), Plain(direct: true)), "its ruin, switched on, shows");
Check(!Shown(true, false, out _, Plain(false, direct: true)), "a child switched off while the site runs stays off");

/* Distance switching is the live camera's: it is worked out again for the lens. */
Check(Shown(true, false, out r, Plain(), Object(6000, false, direct: true)) && r == 6000, "an object switched off by distance shows, within its range");
Check(Shown(true, false, out r, Plain(), Object(6000, true, direct: true)) && r == 6000, "and one switched on keeps its range too");
Check(Shown(false, false, out r, Renderers(3000)) && r == 3000, "a renderer switched off by distance shows, within its range");
Check(Shown(false, false, out r, Plain(), Renderers(3000), Plain(direct: true)) && r == 3000, "so does one below a switched root");
Check(Shown(true, false, out r, Renderers(9000), Object(3000, false), Plain(direct: true)) && r == 3000, "the nearest range holds, as the game's last switch does");
Check(!Shown(false, false, out _, Plain(), Renderers(3000, false), Plain(direct: true)), "a switched root that is itself off stays off");
Check(Shown(true, false, out r, Object(Always, false)) && float.IsPositiveInfinity(r), "an object kept on always shows at any distance");

/* A sphere that is not running switches its site's children off, which says nothing of the buildings. */
Check(Shown(true, true, out _, Plain(), Plain(false, direct: true)), "a child the sphere holds off shows");
Check(!Shown(true, true, out _, Plain(false), Plain(true, direct: true)), "what is off below it still stays off");
Check(!Shown(true, false, out _, Plain(false, direct: true)), "a child off with the sphere running stays off");

/* Order by range, farthest first. */
var unsorted = new float[] { 500, Always, 2000, 500, 8000 };
var order = PastSiteCull.ByRange(unsorted, unsorted.Length);
Check(order.SequenceEqual(new[] { 1, 4, 2, 0, 3 }), $"ordered farthest first, ties as found ({string.Join(",", order)})");

/* Picking for one camera, the site's axes being the camera's (x right, y up, z ahead). */
double[] Facing(double x, double y, double z) => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, x, y, z };
int Pick(float[] centres, float[] radii, float[] ranges, int[] layers, double[] toView, double distance, double radPerPx, int seen, out int[] into)
{
    into = new int[ranges.Length];
    return PastSiteCull.Pick(centres, radii, ranges, layers, ranges.Length, toView, 1, 0.75, distance, radPerPx, seen, into);
}
var all = 1 << 15;
var c = new float[] { 0, 0, 100, 0, 0, 100, 0, 0, 100 };
var radii = new float[] { 10, 10, 10 };
var ranges = new float[] { Always, 5000, 1000 };
var layers = new[] { 15, 15, 15 };
Check(Pick(c, radii, ranges, layers, Facing(0, 0, 0), 500, 0, all, out var got) == 3, "all within range and in view");
Check(Pick(c, radii, ranges, layers, Facing(0, 0, 0), 2000, 0, all, out got) == 2 && got.Take(2).SequenceEqual(new[] { 0, 1 }), "a lens farther than a range loses what it governs");
Check(Pick(c, radii, ranges, layers, Facing(0, 0, 0), 1000, 0, all, out _) == 2, "at exactly the range, the game shows it no longer");
Check(Pick(c, radii, ranges, layers, Facing(0, 0, 0), 9000, 0, all, out _) == 1, "only what shows always is left far off");
Check(Pick(c, radii, ranges, new[] { 15, 4, 15 }, Facing(0, 0, 0), 500, 0, all, out got) == 2 && !got.Take(2).Contains(1), "a layer the live camera does not draw is left out");

/* View. */
var one = new float[] { 0, 0, 0 };
var r10 = new float[] { 10 };
var alw = new[] { Always };
var l15 = new[] { 15 };
Check(Pick(one, r10, alw, l15, Facing(0, 0, -50), 50, 0, all, out _) == 0, "behind the lens");
Check(Pick(one, r10, alw, l15, Facing(0, 0, -5), 5, 0, all, out _) == 1, "round the lens");
Check(Pick(one, r10, alw, l15, Facing(130, 0, 100), 165, 0, all, out _) == 0, "off to the side");
Check(Pick(one, r10, alw, l15, Facing(105, 0, 100), 145, 0, all, out _) == 1, "at the side, but reaching into the frame");
Check(Pick(one, r10, alw, l15, Facing(0, 90, 100), 135, 0, all, out _) == 0, "above the frame, which is narrower than it is wide");
var turned = new double[] { 0, 0, 1, 0, 1, 0, -1, 0, 0, 0, 0, 0 };
Check(Pick(new float[] { -100, 0, 0 }, r10, alw, l15, turned, 100, 0, all, out _) == 1, "a site turned about the lens is turned with it");
Check(Pick(new float[] { 100, 0, 0 }, r10, alw, l15, turned, 100, 0, all, out _) == 0, "and what it turns away is out of view");

/* Size. */
double perPx = 2 * 0.75 / 720;
Check(Pick(one, new float[] { 0.5f }, alw, l15, Facing(0, 0, 100), 100, perPx, all, out _) == 1, "a metre across at 100 m is several pixels");
Check(Pick(one, new float[] { 0.5f }, alw, l15, Facing(0, 0, 10000), 10000, perPx, all, out _) == 0, "and well under one at 10 km");
Check(Pick(one, new float[] { 30 }, alw, l15, Facing(0, 0, 10000), 10000, perPx, all, out _) == 1, "a building at 10 km is not");
Check(Pick(one, new float[] { 0.5f }, alw, l15, Facing(0, 0, 0.2), 0.2, perPx, all, out _) == 1, "nothing round the lens is too small");

/* A whole site. */
const double R = 600000;
Check(!PastSiteCull.Away(R + 100, R + 70, 300, R, 2000, 1e6, Always), "the site the lens stands in");
Check(PastSiteCull.Away(R + 100, R + 70, 5000, R, 2000, 2500, Always), "beyond the far plane");
Check(!PastSiteCull.Away(R + 100, R + 70, 4000, R, 2000, 2500, Always), "reaching inside it");
Check(PastSiteCull.Away(R + 100, R + 70, 5000, R, 200, 1e6, 3000), "the lens beyond all its ranges");
Check(PastSiteCull.Away(R + 100, R + 70, 300000, R, 2000, 1e7, Always), "a site round the curve of the body, from near the ground");
Check(!PastSiteCull.Away(R + 10000, R + 70, 150000, R, 2000, 1e7, Always), "the same site over the horizon from 10 km up");
Check(!PastSiteCull.Away(R - 20, R + 70, 3000, R, 2000, 1e7, Always), "a lens under the sea still sees the shore");

Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;
