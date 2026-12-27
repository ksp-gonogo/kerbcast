using System;
using System.Collections.Generic;
using System.Linq;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

const double Kerbin = 600000, Mun = 200000, Gilly = 13000;
const int Res = 14;

/* Rolling hills up to about 3 km, some of it below datum. */
double Hills(double x, double y, double z) =>
    1500 * Math.Sin(9 * x + 1) * Math.Cos(7 * z) + 400 * Math.Sin(60 * y + 20 * x) + 30 * Math.Sin(900 * z + 300 * x);

/* The quad grid, against an independent walk of stock's own steps: PQ.Subdivide's centres and PQS.BuildQuad's vertices. */
var faces = StockWalk.FloatFaces();
foreach (int max in new[] { 6, 8, 10 })
{
    var grid = new PastGroundGrid(Kerbin, Res, max, faces);
    var rnd = new Random(max);
    int exact = 0, tried = 0;
    double worst = 0;
    for (int t = 0; t < 4000; t++)
    {
        int face = rnd.Next(6), n = 1 << max, qx = rnd.Next(n), qy = rnd.Next(n);
        /* Off the quad's low edges, whose shared vertices the grid gives to the neighbour's copy, and off its high ones. */
        int i = rnd.Next(1, Res), j = rnd.Next(1, Res);
        var s = StockWalk.Vertex(faces[face], max, qx, qy, i, j, Res);
        grid.Direction(face, max, qx * Res + (Res - i), qy * Res + (Res - j), out double x, out double y, out double z);
        tried++;
        if (s.x == x && s.y == y && s.z == z) exact++;
        worst = Math.Max(worst, Kerbin * Math.Sqrt((s.x - x) * (s.x - x) + (s.y - y) * (s.y - y) + (s.z - z) * (s.z - z)));
    }
    Check(exact == tried, $"level {max}: {exact} of {tried} vertices inside quads are bit for bit stock's (worst {worst * 1000:F3} mm)");
    double edge = 0;
    for (int t = 0; t < 4000; t++)
    {
        int face = rnd.Next(6), n = 1 << max, qx = rnd.Next(n), qy = rnd.Next(n), j = rnd.Next(0, Res + 1);
        int i = rnd.Next(2) * Res;
        var s = StockWalk.Vertex(faces[face], max, qx, qy, i, j, Res);
        grid.Direction(face, max, qx * Res + (Res - i), qy * Res + (Res - j), out double x, out double y, out double z);
        edge = Math.Max(edge, Kerbin * Math.Sqrt((s.x - x) * (s.x - x) + (s.y - y) * (s.y - y) + (s.z - z) * (s.z - z)));
    }
    Check(edge < 0.25, $"level {max}: quad edge vertices are within float rounding of both of stock's copies (worst {edge * 100:F1} cm)");
}

/* Every level uses the same vertices, and faces share their edges. */
{
    var grid = new PastGroundGrid(Kerbin, Res, 10, faces);
    var rnd = new Random(3);
    bool same = true;
    for (int t = 0; t < 2000; t++)
    {
        int f = rnd.Next(6), level = rnd.Next(0, 10), side = Res << level, a = rnd.Next(side + 1), b = rnd.Next(side + 1);
        grid.Direction(f, level, a, b, out double x, out double y, out double z);
        grid.Direction(f, level + 1, 2 * a, 2 * b, out double X, out double Y, out double Z);
        same &= x == X && y == Y && z == Z;
    }
    Check(same, "a vertex shared by two levels is the same point to the last bit");

    bool back = true, touch = true;
    for (int level = 0; level <= 6; level++)
        for (int t = 0; t < 400; t++)
        {
            int n = 1 << level;
            long key = PastGroundGrid.Key(rnd.Next(6), level, rnd.Next(n), rnd.Next(n));
            for (int e = 0; e < 4; e++)
            {
                long other = grid.Neighbour(key, e);
                bool found = false;
                for (int o = 0; o < 4; o++) found |= grid.Neighbour(other, o) == key;
                back &= found;
                touch &= Edge(grid, key, e).All(p => Enumerable.Range(0, 4).Any(o => Edge(grid, other, o).Contains(p)));
            }
        }
    Check(back, "a tile's neighbour across any edge, face edges included, has it for a neighbour");
    Check(touch, "neighbouring tiles share their edge vertices to the last bit, across face edges too");
}

/* The index buffers: every stitch covers the tile once, with nothing left on a coarser edge that the coarser tile lacks. */
{
    var sets = PastGroundGrid.BuildIndices(Res);
    bool area = true, skips = true, winding = true;
    int side = Res + 1;
    for (int mask = 0; mask < 16; mask++)
    {
        double sum = 0;
        for (int t = 0; t < sets[mask].Length; t += 3)
        {
            int p = sets[mask][t], q = sets[mask][t + 1], r = sets[mask][t + 2];
            double cross = (q % side - p % side) * (double)(r / side - p / side) - (q / side - p / side) * (double)(r % side - p % side);
            sum += Math.Abs(cross) / 2;
            winding &= cross <= 0;
            foreach (int v in new[] { p, q, r })
            {
                int a = v % side, b = v / side;
                if ((mask & 1) != 0 && a == 0 && b % 2 == 1) skips = false;
                if ((mask & 2) != 0 && a == Res && b % 2 == 1) skips = false;
                if ((mask & 4) != 0 && b == 0 && a % 2 == 1) skips = false;
                if ((mask & 8) != 0 && b == Res && a % 2 == 1) skips = false;
            }
        }
        area &= sum == Res * Res;
    }
    Check(area, "each of the 16 edge stitches covers the tile exactly once");
    Check(winding, "and never folds a triangle over");
    Check(skips, "and uses no vertex a coarser neighbour does not have");
    var stock = StockWalk.Triangles(Res);
    var ours = new HashSet<string>(Tris(sets[0], side, v => v));
    Check(ours.SetEquals(Tris(stock, side, v => side * side - 1 - v)), "unstitched, the triangles are stock's, diagonals and winding included");
}

/* Whole ground, for lenses from 2 m to 100 km on bodies of several sizes, at stock's terrain settings from High down to Low. */
foreach (var (name, radius, max, detail) in new[] { ("Kerbin High", Kerbin, 10, 8.0), ("Kerbin Low", Kerbin, 8, 4.0), ("Mun Default", Mun, 8, 6.0), ("Gilly", Gilly, 4, 4.0) })
    foreach (double height in new[] { 2.0, 200.0, 10000.0, 100000.0 })
    {
        double relief = radius == Gilly ? 0.3 : 1;
        var w = new World(radius, max, faces, (x, y, z) => radius + relief * Hills(x, y, z), PastGroundMath.TileCapacity, split: new PastGroundSplit(radius, detail, 1, 2, max));
        /* Near a corner of the cube, where three faces meet, and elsewhere. */
        foreach (var dir in new[] { Unit(1, 0.999, 1.001), Unit(0.3, 0.1, 0.9) })
        {
            var lens = w.Above(dir, height);
            w.Tiles.Aim(lens.x, lens.y, lens.z);
            int samples0 = w.Samples;
            w.Finish();
            string at = $"{name} {height:F0} m{(dir == Unit(0.3, 0.1, 0.9) ? "" : " at a cube corner")}";
            Check(w.Tiles.Complete && w.Tiles.NearReady, $"{at}: complete, {w.Tiles.Drawn.Count} tiles drawn, {w.Tiles.WantedCount} built, {w.Samples - samples0} heights");
            Check(w.Tiles.WantedCount <= PastGroundMath.TileCapacity * 0.85, $"{at}: leaves room for the path ahead ({w.Tiles.WantedCount} of {PastGroundMath.TileCapacity})");
            Check(w.Holes(out int open) == 0, $"{at}: no gap or T-junction inside the drawn ground ({open} edges on its rim)");
            double horizon = Math.Acos(Math.Min(1, radius / Len(lens)));
            Check(w.RimAngle(lens) >= Math.Min(horizon, 3.0), $"{at}: reaches the horizon");
            Check(w.Finest() == w.LevelUnder(lens), $"{at}: finest under the lens (level {w.Finest()})");
            if (height == 2) Check(w.Finest() == max, $"{at}: on the ground the nearest ring is stock's finest quads");
        }
    }

/* Hills seen over the horizon. */
Check(PastGroundMath.ReachRad(Kerbin + 2, Kerbin, Kerbin + 6700) * Kerbin > 85000, "a lens on the ground reaches peaks far past its own horizon");
Check(Math.Abs(PastGroundMath.ReachRad(Kerbin + 100000, Kerbin, Kerbin) - Math.Acos(6.0 / 7)) < 1e-12, "on a smooth sphere the reach is the horizon");
Check(PastGroundMath.ReachRad(Kerbin, double.NaN, double.NaN) > 0.05, "unusable height limits still give a reach");

/* The budget. */
{
    double now = 0;
    var w = new World(Kerbin, 10, faces, (x, y, z) => { now += 0.02; return Kerbin + Hills(x, y, z); }, 2000, () => now);
    var lens = w.Above(Unit(0.3, 0.1, 0.9), 2);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    int frames = 0;
    double worst = 0;
    int drawnAt = -1, nearAt = -1;
    bool alwaysWhole = true;
    while (!w.Tiles.Complete && frames < 5000)
    {
        double from = now;
        w.Tiles.Work(2.0);
        worst = Math.Max(worst, now - from);
        frames++;
        w.Tiles.Aim(lens.x, lens.y, lens.z);
        if (w.Tiles.NearReady && nearAt < 0) nearAt = frames;
        if (w.Tiles.Drawn.Count > 0)
        {
            if (drawnAt < 0) drawnAt = frames;
            if (frames % 25 == 0) alwaysWhole &= w.Holes(out _) == 0;
        }
    }
    Check(w.Tiles.Complete, $"at 20 us a height and 2 ms a frame the ground is whole after {frames} frames, coarse from frame {drawnAt}, nearest ring from {nearAt}");
    Check(worst <= 2.0 + 0.0401, $"no slice runs past its budget by more than a height (worst {worst:F2} ms)");
    Check(alwaysWhole, "what is drawn while it builds never has a gap");
    double t0 = now;
    w.Tiles.Work(0);
    Check(now - t0 <= 0.0201, "no budget, no work");
}

/* Reuse as the lens moves. */
{
    var w = new World(Kerbin, 10, faces, (x, y, z) => Kerbin + Hills(x, y, z), 2000);
    var dir = Unit(0.3, 0.1, 0.9);
    var lens = w.Above(dir, 50);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    int first = w.Samples;
    var near = w.Above(Unit(0.3 + 5.0 / Kerbin, 0.1, 0.9), 50);
    w.Tiles.Aim(near.x, near.y, near.z);
    w.Finish();
    Check(w.Samples - first <= 2, $"a 5 m move rebuilds nothing ({w.Samples - first} heights)");
    int before = w.Samples;
    var far = w.Above(Unit(0.3 + 1000.0 / Kerbin, 0.1, 0.9), 50);
    w.Tiles.Aim(far.x, far.y, far.z);
    w.Finish();
    Check(w.Samples - before < first / 4, $"a 1 km move reuses most of the ground ({w.Samples - before} heights against {first})");
    var clock = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 200; i++)
    {
        var p = w.Above(Unit(0.3 + 1000.0 / Kerbin, 0.1, 0.9), 50 + 40 * (i % 2));
        w.Tiles.Aim(p.x, p.y, p.z);
    }
    Console.WriteLine($"     settling what to draw after a real move takes {clock.Elapsed.TotalMilliseconds / 200:F2} ms here");
    int there = w.Samples;
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    Check(w.Samples - there <= 2, $"and going back costs nothing ({w.Samples - there} heights)");
}

/* Cameras sharing ground draw what its lead aimed it at, however far apart they are. */
{
    var w = new World(Kerbin, 10, faces, (x, y, z) => Kerbin + Hills(x, y, z), 2000);
    var lead = w.Above(Unit(0.3, 0.1, 0.9), 50);
    var other = w.Above(Unit(0.3 + 80.0 / Kerbin, 0.1, 0.9), 50);
    w.Tiles.Settle(lead.x, lead.y, lead.z);
    Check(w.Tiles.LensX != 0, "ground never aimed is aimed by the first to settle it");
    w.Tiles.Aim(lead.x, lead.y, lead.z);
    w.Finish();
    double lensX = w.Tiles.LensX;
    int drawn = w.Tiles.Drawn.Count, samples = w.Samples;
    for (int i = 0; i < 20; i++)
    {
        w.Tiles.Aim(lead.x, lead.y, lead.z);
        w.Tiles.Settle(other.x, other.y, other.z);
    }
    Check(w.Samples == samples && w.Tiles.LensX == lensX && w.Tiles.Drawn.Count == drawn,
        $"a camera 80 m from the lead does not plan the ground again for itself each frame ({w.Samples - samples} heights)");
}

/* The path prepared ahead, and no garbage once warm. */
{
    var low = new PastGroundSplit(Kerbin, 4, 1, 2, 10);
    var w = new World(Kerbin, 10, faces, (x, y, z) => Kerbin + Hills(x, y, z), 900, split: low);
    const int n = 60;
    var path = new double[3 * n];
    for (int i = 0; i < n; i++)
    {
        var p = w.Above(Unit(0.3 + i * 400.0 / Kerbin, 0.1, 0.9), 6000 - 100 * i);
        path[3 * i] = p.x; path[3 * i + 1] = p.y; path[3 * i + 2] = p.z;
    }
    w.Tiles.PreparePath(path, n);
    for (int k = 0; k < 20000 && w.Tiles.PreparedCount < n; k++) w.Tiles.Work(1000);
    Check(w.Tiles.PreparedCount == n, $"a 24 km descent is prepared whole ({w.Tiles.PreparedCount} of {n} points, {w.Samples} heights, {w.Tiles.ReadyCount} tiles)");
    int built = w.Samples;
    bool ready = true;
    for (int i = 0; i < n; i++)
    {
        w.Tiles.Aim(path[3 * i], path[3 * i + 1], path[3 * i + 2]);
        ready &= w.Tiles.NearReady && w.Tiles.Complete;
    }
    Check(ready && w.Samples - built <= n, "every point along it is then ready the moment the lens is there");

    var small = new World(Kerbin, 10, faces, (x, y, z) => Kerbin + Hills(x, y, z), 800, split: low);
    var longPath = new double[3 * 200];
    for (int i = 0; i < 200; i++)
    {
        var p = small.Above(Unit(0.3 + i * 5000.0 / Kerbin, 0.1, 0.9), 500);
        longPath[3 * i] = p.x; longPath[3 * i + 1] = p.y; longPath[3 * i + 2] = p.z;
    }
    small.Tiles.PreparePath(longPath, 200);
    small.Tiles.Aim(longPath[0], longPath[1], longPath[2]);
    for (int k = 0; k < 50; k++) small.Tiles.Work(1000);
    small.Tiles.Refresh();
    int ahead = small.Tiles.PreparedCount;
    Check(ahead > 0 && ahead < 200 && small.Tiles.Complete, $"with too few tiles for the path it prepares what fits ({ahead} points) and keeps the ground in view");
    ready = true;
    for (int i = 0; i < 200; i++)
    {
        small.Tiles.Aim(longPath[3 * i], longPath[3 * i + 1], longPath[3 * i + 2]);
        for (int k = 0; k < 3; k++) small.Tiles.Work(1000);
        small.Tiles.Aim(longPath[3 * i], longPath[3 * i + 1], longPath[3 * i + 2]);
        ready &= small.Tiles.Complete;
    }
    Check(ready && small.Tiles.PreparedCount == 200, "and goes on along the path as the lens frees the ground behind it");

    void Sweep()
    {
        for (int i = 0; i < 200; i++)
        {
            small.Tiles.Aim(longPath[3 * i], longPath[3 * i + 1], longPath[3 * i + 2]);
            small.Tiles.Work(1000);
        }
    }
    small.Sink.Keep = false;
    Sweep();
    Sweep();
    long was = GC.GetAllocatedBytesForCurrentThread();
    int had = small.Samples;
    Sweep();
    long made = GC.GetAllocatedBytesForCurrentThread() - was;
    Check(made == 0 && small.Samples > had, $"moving and building once warm makes no garbage ({made} bytes over {small.Samples - had} heights)");
}

/* Bad heights. */
foreach (var (what, bad) in new (string, Func<double>)[]
{
    ("a height function that throws", () => throw new InvalidOperationException("broken pack")),
    ("a height that is not a number", () => double.NaN),
    ("an infinite height", () => double.PositiveInfinity),
    ("a height of nothing", () => 0),
    ("a height far past the body", () => 1e12),
})
{
    int calls = 0;
    var w = new World(Kerbin, 8, faces, (x, y, z) => ++calls > 3000 ? bad() : Kerbin + Hills(x, y, z), 900);
    var lens = w.Above(Unit(0.3, 0.1, 0.9), 2);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    for (int k = 0; k < 10; k++) w.Tiles.Work(1000);
    int after = calls;
    w.Tiles.Work(1000);
    Check(w.Tiles.Failure != null && w.Tiles.Drawn.Count == 0 && !w.Tiles.NearReady && calls == after, $"{what} means no ground, and it stops asking ({w.Tiles.Failure})");
    Check(w.Heights.Begun == w.Heights.Ended, "and the height source is always put back");
}
{
    var w = new World(Kerbin, 8, faces, (x, y, z) => Kerbin + Hills(x, y, z), 900);
    var lens = w.Above(Unit(0.3, 0.1, 0.9), 2);
    w.Tiles.PreparePath(new[] { lens.x, lens.y, lens.z }, 1);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    for (int k = 0; k < 50; k++) w.Tiles.Work(1000);
    Check(w.Tiles.PreparedCount == 1 && !w.Heights.Nested && w.Heights.Begun == w.Heights.Ended, "planning the path while building never marks the live terrain twice over");
    foreach (bool building in new[] { true, false })
    {
        w = new World(Kerbin, 8, faces, (x, y, z) => Kerbin + Hills(x, y, z), 900);
        if (building) w.Tiles.Aim(lens.x, lens.y, lens.z);
        w.Heights.BeginThrows = true;
        try
        {
            if (building) w.Tiles.Work(1);
            else w.Tiles.Aim(lens.x, lens.y, lens.z);
        }
        catch (InvalidOperationException) { }
        Check(w.Heights.Begun == w.Heights.Ended && w.Tiles.Failure != null, "a height source that throws as it is readied is put back, and means no ground");
    }
}
{
    var w = new World(Kerbin, 8, faces, (x, y, z) => Kerbin, 900);
    w.Tiles.Aim(double.NaN, 0, 0);
    Check(w.Tiles.Drawn.Count == 0 && !w.Tiles.NearReady, "a lens that is nowhere gets no ground");
}

/* Normals, the sea and the texture mapping. */
{
    var w = new World(Kerbin, 10, faces, (x, y, z) => Kerbin + 1000 * Math.Sin(400 * x), 2000);
    var lens = w.Above(Unit(0.2, 0.1, 0.9), 2);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    double worst = 1, steepest = 1;
    foreach (var d in w.Tiles.Drawn.Where(d => PastGroundGrid.LevelOf(d.Tile.Key) == 10))
    {
        var m = w.Sink.Meshes[d.Tile.Slot];
        for (int i = 0; i < m.N.Length; i += 3)
        {
            double px = d.Tile.X + m.P[i], py = d.Tile.Y + m.P[i + 1], pz = d.Tile.Z + m.P[i + 2], r = Math.Sqrt(px * px + py * py + pz * pz);
            double ux = px / r, uy = py / r, uz = pz / r;
            /* The surface r = R + f(dir): its normal is dir less the slope of f along the sphere. */
            double g = 1000 * 400 * Math.Cos(400 * ux) / r;
            double nx = ux - g * (1 - ux * ux), ny = uy + g * ux * uy, nz = uz + g * ux * uz, l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            worst = Math.Min(worst, (nx * m.N[i] + ny * m.N[i + 1] + nz * m.N[i + 2]) / l);
            steepest = Math.Min(steepest, ux * m.N[i] + uy * m.N[i + 1] + uz * m.N[i + 2]);
        }
    }
    Check(worst > 0.9999 && steepest < 0.9, $"normals follow the slopes (worst agreement {worst:F6}, steepest slope {Math.Acos(steepest) * 180 / Math.PI:F0} deg)");
}
{
    var w = new World(Kerbin, 8, faces, (x, y, z) => Kerbin + 300 * Math.Sin(200 * x), 2000, sea: true);
    var lens = w.Above(Unit(0.2, 0.1, 0.9), 2);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    bool flat = true, right = true;
    int seas = 0;
    foreach (var d in w.Tiles.Drawn)
    {
        var m = w.Sink.Meshes[d.Tile.Slot];
        right &= d.Tile.HasSea == (d.Tile.MinHeight < 0);
        if (!d.Tile.HasSea) continue;
        seas++;
        for (int i = 0; i < m.S.Length; i += 3)
        {
            double px = d.Tile.X + m.S[i], py = d.Tile.Y + m.S[i + 1], pz = d.Tile.Z + m.S[i + 2];
            flat &= Math.Abs(Math.Sqrt(px * px + py * py + pz * pz) - Kerbin) < 0.05;
        }
    }
    Check(seas > 0 && flat, "the sea lies flat at datum");
    Check(right, "and only where the ground dips below it");
}
{
    foreach (var (su, u0, sv, v0) in new[] { (1.0, 0.0, 1.0, 0.5), (-1.0, 0.75, 1.0, 0.5), (1.0, 0.25, -1.0, 0.5) })
    {
        var (v, uv) = Sphere((lon, lat) => (Frac(u0 + su * lon / (2 * Math.PI)), v0 + sv * lat / Math.PI));
        var map = PastGroundUv.Fit(v, uv, uv.Length / 2);
        Check(map.Ok && map.USign == su && map.VSign == sv && Math.Abs(Frac(map.U0 - u0 + 0.5) - 0.5) < 1e-3 && Math.Abs(map.V0 - v0) < 1e-3,
            $"finds a mesh's own mapping: u {(su > 0 ? "east" : "west")} from {u0}, v {(sv > 0 ? "north" : "south")}");
    }
    var (cv, cuv) = Sphere((lon, lat) => (0.5 + 0.5 * Math.Sin(lon) * Math.Cos(lat), 0.5 + 0.5 * Math.Sin(lat)));
    Check(!PastGroundUv.Fit(cv, cuv, cuv.Length / 2).Ok, "a mapping that is not longitude and latitude is refused, not guessed");
    Check(!PastGroundUv.Fit(new float[0], new float[0], 0).Ok, "and so is a mesh with none");
}
{
    var w = new World(Mun, 7, faces, (x, y, z) => Mun, 2000);
    var lens = w.Above(Unit(-1, 0.05, 0.001), 100000);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    bool smooth = true;
    foreach (var d in w.Tiles.Drawn)
    {
        var m = w.Sink.Meshes[d.Tile.Slot];
        for (int i = 2; i < m.Uv.Length; i += 2)
            if (i / 2 % (Res + 1) != 0 && Math.Abs(m.Uv[i + 1] - 0.5) < 0.3) smooth &= Math.Abs(m.Uv[i] - m.Uv[i - 2]) < 0.2;
    }
    Check(smooth, "the texture does not run backwards across the seam at 180 degrees");
}
{
    /* Longitude means nothing at the pole itself, so its vertex must not drag a tile's texture round from some other meridian. */
    var w = new World(Mun, 7, faces, (x, y, z) => Mun, 2000);
    var lens = w.Above(Unit(0.0001, 1, 0.0002), 3000);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    var idx = PastGroundGrid.BuildIndices(Res);
    int poles = 0, inside = 0;
    /* A whole face is only drawn on the far side of the body, out of sight, and has the map's seam inside it besides. */
    foreach (var d in w.Tiles.Drawn.Where(d => PastGroundGrid.LevelOf(d.Tile.Key) > 0))
    {
        var m = w.Sink.Meshes[d.Tile.Slot];
        var tri = idx[d.Stitch];
        for (int t = 0; t < tri.Length; t += 3)
            for (int k = 0; k < 3; k++)
            {
                int p = tri[t + k];
                double px = d.Tile.X + m.S[3 * p], pz = d.Tile.Z + m.S[3 * p + 2];
                if (px * px + pz * pz > 1) continue;
                double a = m.Uv[2 * tri[t + (k + 1) % 3]], b = m.Uv[2 * tri[t + (k + 2) % 3]], u = m.Uv[2 * p];
                poles++;
                if (u >= Math.Min(a, b) - 1e-6 && u <= Math.Max(a, b) + 1e-6) inside++;
            }
    }
    Check(poles >= 4 && inside == poles, $"the pole's texture lies among its neighbours' in every triangle that meets it ({inside} of {poles})");
}

{
    var rng = new Random(7);
    bool across = true, uGrows = true, vGrows = true;
    foreach (var (su, sv) in new[] { (1.0, 1.0), (-1.0, 1.0), (1.0, -1.0), (-1.0, -1.0) })
    {
        var map = new PastGroundUv(0.3, su, 0.5, sv);
        for (int k = 0; k < 2000; k++)
        {
            var d = Unit(rng.NextDouble() * 2 - 1, rng.NextDouble() * 1.6 - 0.8, rng.NextDouble() * 2 - 1);
            /* A slope up to about 40 degrees off the sphere, as ground's own normals are. */
            var n = Unit(d.x + 0.4 * (rng.NextDouble() * 2 - 1), d.y + 0.4 * (rng.NextDouble() * 2 - 1), d.z + 0.4 * (rng.NextDouble() * 2 - 1));
            if (!map.Tangent(d.x, d.y, d.z, n.x, n.y, n.z, out double tx, out double ty, out double tz, out double w)) { across = false; continue; }
            across &= Math.Abs(tx * n.x + ty * n.y + tz * n.z) < 1e-9 && Math.Abs(tx * tx + ty * ty + tz * tz - 1) < 1e-9 && Math.Abs(w) == 1;
            double bx = (n.y * tz - n.z * ty) * w, by = (n.z * tx - n.x * tz) * w, bz = (n.x * ty - n.y * tx) * w;
            const double e = 1e-5;
            map.At(d.x, d.y, d.z, out double u0, out double v0);
            var a = Unit(d.x + e * tx, d.y + e * ty, d.z + e * tz);
            map.At(a.x, a.y, a.z, out double u1, out _);
            var b = Unit(d.x + e * bx, d.y + e * by, d.z + e * bz);
            map.At(b.x, b.y, b.z, out _, out double v2);
            uGrows &= Frac(u1 - u0 + 0.5) - 0.5 > 0;
            vGrows &= v2 - v0 > 0;
        }
    }
    Check(across, "a tangent lies across its normal, one long, with w plus or minus one");
    Check(uGrows, "and points where the texture's u grows, whichever way the mesh runs it");
    Check(vGrows, "and the normal crossed with it, times w, where v grows, as Unity's shaders read it");

    var layout = new PastGroundUv(0.25, -1, 0.5, 1);
    var (mv, muv) = Sphere((lon, lat) => (Frac(0.25 - lon / (2 * Math.PI)), 0.5 + lat / Math.PI));
    int count = muv.Length / 2;
    var normals = new float[3 * count];
    var tangents = new float[4 * count];
    for (int i = 0; i < count; i++)
    {
        var d = Unit(mv[3 * i], mv[3 * i + 1], mv[3 * i + 2]);
        normals[3 * i] = (float)d.x; normals[3 * i + 1] = (float)d.y; normals[3 * i + 2] = (float)d.z;
        layout.Tangent(d.x, d.y, d.z, d.x, d.y, d.z, out double tx, out double ty, out double tz, out double w);
        tangents[4 * i] = (float)tx; tangents[4 * i + 1] = (float)ty; tangents[4 * i + 2] = (float)tz; tangents[4 * i + 3] = (float)w;
    }
    Check(layout.TangentsMatch(mv, normals, tangents, count) == true, "a scaled mesh whose tangents follow its texture is taken as matching");
    var flipped = (float[])tangents.Clone();
    for (int i = 3; i < flipped.Length; i += 4) flipped[i] = -flipped[i];
    Check(layout.TangentsMatch(mv, normals, flipped, count) == false, "one with v the other way round is not");
    Check(layout.TangentsMatch(mv, normals, new float[0], count) == null, "and one with no tangents says so");

    Check(!PastGroundMath.ReliefFromMap(Mun, 7, 14, 2048) && PastGroundMath.ReliefFromMap(Mun, 4, 14, 2048),
        "the Mun's finest tiles light by their own shape, its coarse ones by a 2048 texel normal map");
    Check(!PastGroundMath.ReliefFromMap(Mun, 0, 14, 0), "with no normal map every tile lights by its own shape");

    /*
     * The Mun as the Deck logged it: reliefMapFromM=307, a 4096 texel map
     * round 200 km. Which tiles take the map goes by their level alone, at
     * every height: the Deck found ground lit by its own coarse shape below
     * any hand-over brighter than live, its crater shadows lost, and still no
     * softer.
     */
    Check(Math.Abs(2 * Math.PI * Mun / 4096 - 307) < 0.5, "the Mun's 4096 texel normal map is 307 m a texel, as logged");
    Check(PastGroundMath.ReliefFromMap(Mun, 6, 14, 4096) && !PastGroundMath.ReliefFromMap(Mun, 7, 14, 4096),
        "the Mun's tiles of level 6 and coarser are the ones the map is finer than");
    Check(PastGroundMath.ReliefFromMap(Kerbin, 7, 14, 8192) && !PastGroundMath.ReliefFromMap(Kerbin, 8, 14, 8192),
        "Kerbin's, with its 8192 texel map (460 m), are those of level 7 and coarser");
}

/*
 * The finest tiles are built for the terrain's own look: each of their
 * vertices asked once through SurfaceAt, at its own place in the mesh,
 * whether the tile is built in one go or across many short slices, and no
 * other tile's.
 */
foreach (bool sliced in new[] { false, true })
{
    const int Max = 8;
    double now = 0;
    var w = new World(Kerbin, Max, faces, (x, y, z) => { now += 0.02; return Kerbin + Hills(x, y, z); }, 2000, () => now, surfaceFrom: Max);
    var lens = w.Above(Unit(0.3, 0.1, 0.9), 2);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    for (int i = 0; i < 20000 && !w.Tiles.Complete; i++)
    {
        w.Tiles.Work(sliced ? 0.5 : 1e9);
        w.Tiles.Aim(lens.x, lens.y, lens.z);
    }
    string how = sliced ? "built half a millisecond at a time" : "built in one go";
    int finest = 0, flagged = 0, wrong = 0, misplaced = 0;
    foreach (var d in w.Tiles.Drawn)
    {
        var m = w.Sink.Meshes[d.Tile.Slot];
        bool fine = PastGroundGrid.LevelOf(d.Tile.Key) >= Max;
        if (fine) finest++;
        if (d.Tile.Surface) flagged++;
        if (d.Tile.Surface != fine || m.HasSurface != fine) wrong++;
        if (!fine) continue;
        for (int v = 0; v < 15 * 15; v++)
        {
            double x = d.Tile.X + m.P[3 * v], y = d.Tile.Y + m.P[3 * v + 1], z = d.Tile.Z + m.P[3 * v + 2], l = Math.Sqrt(x * x + y * y + z * z);
            int o = PastGroundMesh.SurfaceStride * v;
            if (m.F[o + 3] != v || Math.Abs(m.F[o] - x / l) > 1e-6 || Math.Abs(m.F[o + 1] - y / l) > 1e-6 || Math.Abs(m.F[o + 2] - z / l) > 1e-6) misplaced++;
        }
    }
    Check(w.Tiles.Complete && finest > 0 && flagged == finest && wrong == 0, $"{how}: the {finest} finest tiles, and no coarser one, carry the terrain's look");
    Check(misplaced == 0, $"{how}: every one of their vertices holds what SurfaceAt gave its own direction ({misplaced} misplaced)");
    Check(w.Heights.SurfaceCalls == w.Sink.Meshes.Values.Count(m => m.HasSurface) * 15 * 15, $"{how}: SurfaceAt is asked once a vertex, never for the skirt ({w.Heights.SurfaceCalls} calls)");
}
{
    var w = new World(Kerbin, 8, faces, (x, y, z) => Kerbin + Hills(x, y, z), 2000);
    var lens = w.Above(Unit(0.3, 0.1, 0.9), 2);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    Check(w.Heights.SurfaceCalls == 0 && w.Tiles.Drawn.All(d => !d.Tile.Surface && !w.Sink.Meshes[d.Tile.Slot].HasSurface),
        "a body whose terrain look cannot be had builds none of it");
}

/* A lens's height is logged once for each band it enters, so the bands split at the marks and nothing else. */
{
    var heights = new[] { double.NaN, -2, 0, 2.99, 3, 9.9, 10, 29, 30, 99.9, 100, double.PositiveInfinity };
    var bands = new[] { -1, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4 };
    bool all = true;
    for (int i = 0; i < heights.Length; i++) all &= PastGroundMath.HeightBand(heights[i]) == bands[i];
    Check(all, "a lens's height band changes at 3, 10, 30 and 100 m, below ground counts as lowest, and no height has none");
}

/* Stock's rule for cutting quads (PQ.UpdateSubdivision), here with the Mun at the Low terrain setting. */
{
    var split = new PastGroundSplit(Mun, 4, 1, 2, 7);
    Check(split.ThresholdM(0) == 800000 && split.ThresholdM(7) == 6250, "a quad's threshold is the radius times the detail distance, halved each level");
    double interval = 6.2831854820251465 * Mun * Math.Atan(Math.Pow(2, -5) / Mun);
    Check(Math.Abs(split.DistanceM(5, 0.01, -25000) - (0.01 * Mun * 1.3 + 25000 - interval)) < 1e-6, "stock's distance: 1.3 times round the body, plus the lens's height either way, less the angular interval");
    Check(split.Splits(0, Math.PI, 1e7) && split.Splits(1, Math.PI, 1e7) && !split.Splits(2, Math.PI, 1e7), "under the coarsest level kept every quad is cut, however far");
    Check(!split.Splits(7, 0, 0) && split.Splits(6, 0, 0), "and none past the finest");
    var odd = new PastGroundSplit(Mun, 0, double.NaN, 9, 7);
    Check(odd.DetailDistance == PastGroundSplit.StockDetailDistance && odd.Threshold == PastGroundSplit.StockThreshold && odd.MinLevel == 7,
        "a sphere's unusable values fall back to stock's defaults, and its coarsest level is never past its finest");

    /* Worked out again here, straight from stock's sums, for each tile as the grid places its middle. */
    bool StockCuts(World w, long key, (double x, double y, double z) lens)
    {
        int level = PastGroundGrid.LevelOf(key);
        if (level >= 7) return false;
        if (level < 2) return true;
        w.Grid.Bounds(key, out double cx, out double cy, out double cz, out _);
        double l = Len(lens), height = l - w.Heights.Fn(lens.x / l, lens.y / l, lens.z / l);
        double gc = Math.Acos(Math.Min(1, (cx * lens.x + cy * lens.y + cz * lens.z) / l)) * Mun * 1.3 + Math.Abs(height)
            - 6.2831854820251465 * Mun * Math.Atan(1.0 / (1 << level) / Mun);
        return gc < Mun * 4 / (1 << level);
    }
    foreach (double height in new[] { 2.0, 3000.0, 25000.0 })
        foreach (var dir in new[] { Unit(0.3, 0.1, 0.9), Unit(1, 0.999, 1.001) })
        {
            var w = new World(Mun, 7, faces, (x, y, z) => Mun + Hills(x, y, z), PastGroundMath.TileCapacity, split: split);
            var lens = w.Above(dir, height);
            w.Tiles.Aim(lens.x, lens.y, lens.z);
            w.Finish();
            string at = $"Mun Low {height:F0} m{(dir == Unit(0.3, 0.1, 0.9) ? "" : " at a cube corner")}";
            bool parents = w.Tiles.Drawn.All(d => PastGroundGrid.LevelOf(d.Tile.Key) == 0 || StockCuts(w, PastGroundGrid.Parent(d.Tile.Key), lens));
            Check(w.Tiles.Complete && parents, $"{at}: every tile drawn is one stock's rule cuts its parent into");
            var under = w.Tiles.Drawn.OrderBy(d =>
            {
                w.Grid.Bounds(d.Tile.Key, out double x, out double y, out double z, out double rad);
                return PastGroundMath.AngleRad(x, y, z, lens.x, lens.y, lens.z) / rad;
            }).First().Tile.Key;
            Check(!StockCuts(w, under, lens), $"{at}: and the tile under the lens is one stock leaves whole (level {PastGroundGrid.LevelOf(under)})");
        }
}

/*
 * The terrain's own look on all of the ground, by the lens's height, with the
 * Mun's planet fade: the terrain fades from 60 km out into the sphere behind it
 * by 120 km, so its look is kept up to there.
 */
{
    const float Start = 60000, End = 120000;
    double Fade(double km) => AerialFog.PlanetFade(km * 1000, Start, End, 0, 1, -1, -1, 0);
    Check(Fade(60) == 0 && Math.Abs(Fade(62) - 1.0 / 30) < 1e-6 && Math.Abs(Fade(90) - 0.5) < 1e-6 && Math.Abs(Fade(119) - 59.0 / 60) < 1e-6 && Fade(121) == 1,
        $"the terrain's fade value goes from 0, wholly drawn, at 60 km through {Fade(62):F3} at 62, {Fade(90):F2} at 90 and {Fade(119):F3} at 119 to 1, wholly faded out, by 121 km");
    Check(PastGroundMath.LookMarginM(End) == 2400, "the margin at the Mun's fade end is 2.4 km");
    Check(PastGroundMath.TerrainLook(false, 62000, End) && PastGroundMath.TerrainLook(false, 90000, End) && PastGroundMath.TerrainLook(false, 117600, End)
        && !PastGroundMath.TerrainLook(false, 119000, End) && !PastGroundMath.TerrainLook(false, 121000, End),
        "coming down, the ground takes the terrain's look 2.4 km under where its fade ends, so at 62 and 90 km but not at 119 or 121");
    Check(PastGroundMath.TerrainLook(true, 119000, End) && PastGroundMath.TerrainLook(true, 120000, End) && !PastGroundMath.TerrainLook(true, 120001, End)
        && !PastGroundMath.TerrainLook(true, 121000, End),
        "going up, it keeps the look until the fade has ended, so one hovering there is not built again and again");
    Check(PastGroundMath.TerrainLook(false, 1e9, double.PositiveInfinity) && !PastGroundMath.TerrainLook(true, double.NaN, End),
        "terrain stock never fades by height always has it, and a lens with no height never");
}

/*
 * A change of look builds every tile drawn again, a slice at a time, each
 * drawn as it was until its replacement is done: the ground stays whole
 * throughout, keeps every tile, and the cost is counted from the change.
 */
{
    const int Max = 8;
    double now = 0;
    var w = new World(Kerbin, Max, faces, (x, y, z) => { now += 0.02; return Kerbin + Hills(x, y, z); }, PastGroundMath.TileCapacity, () => now,
        surfaceFrom: Max, split: new PastGroundSplit(Kerbin, 4, 1, 2, Max));
    var lens = w.Above(Unit(0.3, 0.1, 0.9), 3000);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    w.Finish();
    var keys = new HashSet<long>(w.Tiles.Drawn.Select(d => d.Tile.Key));
    double spentBefore = w.Tiles.RebuildMs;
    w.Tiles.SetSurfaceFrom(Max);
    Check(w.Tiles.RebuildMs == spentBefore, "asking for the look already had changes nothing");
    w.Tiles.SetSurfaceFrom(0);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    int unstyled = w.Tiles.Unstyled, frames = 0;
    int coarse = keys.Count(k => PastGroundGrid.LevelOf(k) < Max);
    Check(w.Tiles.RebuildMs == 0 && unstyled == coarse && coarse > 0, $"a change of look counts its cost afresh, and the {coarse} tiles drawn coarser than the finest are to be built again");
    bool whole = true, kept = true, meshes = true;
    double worst = 0, sum = 0;
    while (w.Tiles.Unstyled > 0 && frames < 100000)
    {
        double from = now;
        w.Tiles.Work(2.0);
        worst = Math.Max(worst, now - from);
        sum += now - from;
        frames++;
        w.Tiles.Aim(lens.x, lens.y, lens.z);
        kept &= w.Tiles.Drawn.Count == keys.Count && w.Tiles.Drawn.All(d => keys.Contains(d.Tile.Key));
        meshes &= w.Tiles.Drawn.All(d => w.Sink.Meshes.ContainsKey(d.Tile.Slot));
        if (frames % 20 == 0) whole &= w.Holes(out _) == 0;
    }
    Check(w.Tiles.Unstyled == 0 && w.Tiles.Drawn.All(d => d.Tile.Surface && w.Sink.Meshes[d.Tile.Slot].HasSurface),
        $"after {frames} frames of 2 ms every tile drawn carries the terrain's look");
    Check(whole && kept && meshes, "and meanwhile the same tiles are drawn, each with a mesh, with no gap");
    Check(Math.Abs(w.Tiles.RebuildMs - sum) < 1e-6 && Math.Abs(w.Tiles.RebuildWorstMs - worst) < 1e-9 && worst <= 2.0 + 0.0401,
        $"the rebuild's cost is its slices', {w.Tiles.RebuildMs:F0} ms in all, the worst frame {w.Tiles.RebuildWorstMs:F2} ms");
    w.Tiles.SetSurfaceFrom(Max);
    w.Tiles.Aim(lens.x, lens.y, lens.z);
    Check(w.Tiles.Unstyled == coarse, "changing back has the same tiles built again");
    for (int i = 0; i < 1000 && w.Tiles.Unstyled > 0; i++)
    {
        w.Tiles.Work(1000);
        w.Tiles.Refresh();
    }
    Check(w.Tiles.Unstyled == 0 && w.Tiles.Drawn.All(d => d.Tile.Surface == (PastGroundGrid.LevelOf(d.Tile.Key) >= Max) && w.Sink.Meshes[d.Tile.Slot].HasSurface == d.Tile.Surface),
        "and changing back leaves the look on the finest tiles alone, as before");
}

GroundPlacement.Run(Check, faces, Hills);
GroundJump.Run(Check, faces, Hills);

Console.WriteLine(failures == 0 ? "\nAll passed." : $"\n{failures} FAILED.");
return failures == 0 ? 0 : 1;

static double Frac(double v) => v - Math.Floor(v);
static double Len((double x, double y, double z) p) => Math.Sqrt(p.x * p.x + p.y * p.y + p.z * p.z);
static (double x, double y, double z) Unit(double x, double y, double z)
{
    double l = Math.Sqrt(x * x + y * y + z * z);
    return (x / l, y / l, z / l);
}
static HashSet<(double, double, double)> Edge(PastGroundGrid g, long key, int e)
{
    var set = new HashSet<(double, double, double)>();
    int x0 = PastGroundGrid.XOf(key) * g.Res, y0 = PastGroundGrid.YOf(key) * g.Res;
    for (int i = 0; i <= g.Res; i++)
    {
        int a = e == 0 ? 0 : e == 1 ? g.Res : i, b = e == 2 ? 0 : e == 3 ? g.Res : i;
        g.Direction(PastGroundGrid.FaceOf(key), PastGroundGrid.LevelOf(key), x0 + a, y0 + b, out double x, out double y, out double z);
        set.Add((x, y, z));
    }
    return set;
}
/* Triangles as text, each turned to start at its smallest vertex so only shape and winding count. */
static IEnumerable<string> Tris(int[] idx, int side, Func<int, int> map)
{
    for (int t = 0; t < idx.Length; t += 3)
    {
        int p = map(idx[t]), q = map(idx[t + 1]), r = map(idx[t + 2]);
        while (p > q || p > r) (p, q, r) = (q, r, p);
        yield return $"{p},{q},{r}";
    }
}
static (float[], float[]) Sphere(Func<double, double, (double, double)> map)
{
    var v = new List<float>();
    var uv = new List<float>();
    for (int i = 0; i <= 40; i++)
        for (int j = 0; j <= 20; j++)
        {
            double lon = -Math.PI + 2 * Math.PI * i / 40, lat = -Math.PI / 2 + Math.PI * j / 20;
            double r = 1000 + 3 * Math.Sin(5 * lon);
            v.Add((float)(r * Math.Cos(lat) * Math.Cos(lon)));
            v.Add((float)(r * Math.Sin(lat)));
            v.Add((float)(r * Math.Cos(lat) * Math.Sin(lon)));
            var (a, b) = map(lon, lat);
            uv.Add((float)a);
            uv.Add((float)b);
        }
    return (v.ToArray(), uv.ToArray());
}

/* Stock's steps written out separately from the code under test, floats where stock has floats. */
static class StockWalk
{
    /* Quaternion.FromToRotation(up, axis) for the six faces, as Unity holds it (float), and its matrix. */
    public static PastGroundFace[] FloatFaces()
    {
        float h = (float)Math.Sqrt(0.5);
        var q = new (float x, float y, float z, float w)[] { (0, 0, -h, h), (0, 0, h, h), (0, 0, 0, 1), (1, 0, 0, 0), (h, 0, 0, h), (-h, 0, 0, h) };
        var faces = new PastGroundFace[6];
        for (int i = 0; i < 6; i++)
        {
            var (x, y, z, w) = q[i];
            float x2 = x * 2f, y2 = y * 2f, z2 = z * 2f;
            var m = new float[]
            {
                1f - (y * y2 + z * z2), x * z2 + w * y2,
                x * y2 + w * z2, y * z2 - w * x2,
                x * z2 - w * y2, 1f - (x * x2 + y * y2),
            };
            double X = x, Y = y, Z = z, W = w;
            var d = new double[]
            {
                1 - 2 * (Y * Y + Z * Z), 2 * (X * Z + W * Y),
                2 * (X * Y + W * Z), 2 * (Y * Z - W * X),
                2 * (X * Z - W * Y), 1 - 2 * (X * X + Y * Y),
            };
            int[] n = i switch { 0 => new[] { 1, 0, 0 }, 1 => new[] { -1, 0, 0 }, 2 => new[] { 0, 1, 0 }, 3 => new[] { 0, -1, 0 }, 4 => new[] { 0, 0, 1 }, _ => new[] { 0, 0, -1 } };
            faces[i] = new PastGroundFace(n[0], n[1], n[2], m, d);
        }
        return faces;
    }

    /* Vertex (i across, j down) of quad (qx, qy) at `level`: centres halve from the root, vertices run from +0.5 down. */
    public static (double x, double y, double z) Vertex(PastGroundFace f, int level, int qx, int qy, int i, int j, int res)
    {
        double px = f.Nx, py = f.Ny, pz = f.Nz, scale = 1;
        for (int l = level - 1; l >= 0; l--)
        {
            double ox = (((qx >> l) & 1) - 0.5) * scale, oz = (((qy >> l) & 1) - 0.5) * scale;
            px += f.Dxu * ox + f.Dxv * oz;
            py += f.Dyu * ox + f.Dyv * oz;
            pz += f.Dzu * ox + f.Dzv * oz;
            scale *= 0.5;
        }
        float s = (float)(1.0 / Math.Pow(2.0, level - 1));
        float step = 1f / res;
        float vx = 0.5f - i * step, vz = 0.5f - j * step;
        float gx = f.Mxu * s * vx + f.Mxv * s * vz + (float)px;
        float gy = f.Myu * s * vx + f.Myv * s * vz + (float)py;
        float gz = f.Mzu * s * vx + f.Mzv * s * vz + (float)pz;
        double x = gx, y = gy, z = gz, len = Math.Sqrt(x * x + y * y + z * z);
        return (x / len, y / len, z / len);
    }

    /* PQS.CreateIndexCache. */
    public static int[] Triangles(int res)
    {
        var t = new List<int>();
        int side = res + 1, v = 0;
        for (int z = 0; z < res; z++, v++)
            for (int x = 0; x < res; x++, v++)
                t.AddRange(new[] { v, v + side, v + 1, v + 1, v + side, v + side + 1 });
        return t.ToArray();
    }
}

sealed class TestHeights : IPastGroundHeights
{
    public Func<double, double, double, double> Fn;
    public int Begun, Ended, Calls;
    public bool Nested, BeginThrows;
    /* As the live terrain's marks are taken: a second Begin before the End would record its own as what to put back. */
    public void Begin()
    {
        Nested |= Begun > Ended;
        Begun++;
        if (BeginThrows) throw new InvalidOperationException("broken pack");
    }
    public double RadiusAt(double x, double y, double z) { Calls++; return Fn(x, y, z); }
    public int SurfaceCalls;
    /* Writes the direction asked for and the vertex it was asked for, so a test can see each landed where its vertex is. */
    public double SurfaceAt(double x, double y, double z, int vertex, float[] into, int at)
    {
        Calls++;
        SurfaceCalls++;
        into[at] = (float)x;
        into[at + 1] = (float)y;
        into[at + 2] = (float)z;
        into[at + 3] = vertex;
        return Fn(x, y, z);
    }
    public void End() => Ended++;
}

sealed class TestSink : IPastGroundSink
{
    public sealed class Copy { public float[] P, N, Uv, S, F; public bool HasSurface; }
    public readonly Dictionary<int, Copy> Meshes = new Dictionary<int, Copy>();
    public bool Keep = true;
    public void Built(PastGroundTile tile, PastGroundMesh m)
    {
        if (!Keep) return;
        Meshes[tile.Slot] = new Copy
        {
            P = (float[])m.Positions.Clone(), N = (float[])m.Normals.Clone(), Uv = (float[])m.Uv.Clone(), S = (float[])m.SeaPositions.Clone(),
            F = (float[])m.Surface.Clone(), HasSurface = m.HasSurface,
        };
    }
}

/* A body with a made-up surface, its tiles, and checks on what they draw. */
sealed class World
{
    public readonly TestHeights Heights = new TestHeights();
    public readonly TestSink Sink = new TestSink();
    public readonly PastGroundTiles Tiles;
    private readonly PastGroundGrid _grid;
    private readonly int[][] _indices;
    public PastGroundGrid Grid => _grid;
    public int Samples => Heights.Calls;

    public World(double radius, int max, PastGroundFace[] faces, Func<double, double, double, double> fn, int capacity, Func<double> clock = null, bool sea = false,
        int surfaceFrom = int.MaxValue, PastGroundSplit? split = null)
    {
        Heights.Fn = fn;
        _grid = new PastGroundGrid(radius, 14, max, faces);
        _indices = PastGroundGrid.BuildIndices(14);
        Tiles = new PastGroundTiles(14, capacity, Sink, clock ?? (() => 0));
        Tiles.Reset(_grid, Heights, radius - 2000, radius + 2000, sea, PastGroundUv.Plain, surfaceFrom, split);
    }

    public (double x, double y, double z) Above((double x, double y, double z) d, double height)
    {
        double r = Heights.Fn(d.x, d.y, d.z) + height;
        return (d.x * r, d.y * r, d.z * r);
    }

    public void Finish()
    {
        for (int i = 0; i < 100 && !(Tiles.Complete && Tiles.Failure == null); i++)
        {
            Tiles.Work(1000);
            Tiles.Refresh();
        }
    }

    private IEnumerable<(double, double, double)[]> Triangles()
    {
        foreach (var d in Tiles.Drawn)
        {
            int f = PastGroundGrid.FaceOf(d.Tile.Key), l = PastGroundGrid.LevelOf(d.Tile.Key);
            int x0 = PastGroundGrid.XOf(d.Tile.Key) * 14, y0 = PastGroundGrid.YOf(d.Tile.Key) * 14;
            var idx = _indices[d.Stitch];
            for (int t = 0; t < idx.Length; t += 3)
            {
                var tri = new (double, double, double)[3];
                for (int k = 0; k < 3; k++)
                {
                    _grid.Direction(f, l, x0 + idx[t + k] % 15, y0 + idx[t + k] / 15, out double x, out double y, out double z);
                    tri[k] = (x, y, z);
                }
                if (tri[0] != tri[1] && tri[1] != tri[2] && tri[0] != tri[2]) yield return tri;
            }
        }
    }

    /*
     * Edges used by one triangle only are the ground's rim or a break in it.
     * A rim belongs to tiles beside ground left out for being past the reach,
     * so any single edge nearer the lens than the reach is a hole.
     */
    public int Holes(out int rim)
    {
        var edges = new Dictionary<((double, double, double), (double, double, double)), int>();
        foreach (var t in Triangles())
            for (int k = 0; k < 3; k++)
            {
                var a = t[k];
                var b = t[(k + 1) % 3];
                var e = a.CompareTo(b) < 0 ? (a, b) : (b, a);
                edges[e] = edges.TryGetValue(e, out int c) ? c + 1 : 1;
            }
        int holes = 0;
        rim = 0;
        foreach (var kv in edges)
        {
            if (kv.Value == 2) continue;
            var ((x, y, z), _) = kv.Key;
            if (kv.Value == 1 && PastGroundMath.AngleRad(x, y, z, Tiles.LensX, Tiles.LensY, Tiles.LensZ) >= Tiles.Reach - 1e-6) rim++;
            else holes++;
        }
        return holes;
    }

    /* How far round the body from the lens the drawn ground goes before its nearest rim. */
    public double RimAngle((double x, double y, double z) lens)
    {
        if (Holes(out int rim) > 0) return -1;
        return rim == 0 ? Math.PI : Tiles.Reach;
    }

    /* The drawn triangles as their meshes hold them, less a point in the body's frame. */
    public IEnumerable<DVec3[]> Placed(double x, double y, double z)
    {
        foreach (var d in Tiles.Drawn)
        {
            var m = Sink.Meshes[d.Tile.Slot];
            var idx = _indices[d.Stitch];
            var from = new DVec3(d.Tile.X - x, d.Tile.Y - y, d.Tile.Z - z);
            for (int t = 0; t < idx.Length; t += 3)
            {
                var tri = new DVec3[3];
                for (int k = 0; k < 3; k++) tri[k] = from + new DVec3(m.P[3 * idx[t + k]], m.P[3 * idx[t + k] + 1], m.P[3 * idx[t + k] + 2]);
                yield return tri;
            }
        }
    }

    public int Finest() => Tiles.Drawn.Max(d => PastGroundGrid.LevelOf(d.Tile.Key));

    public int LevelUnder((double x, double y, double z) lens)
    {
        double l = Math.Sqrt(lens.x * lens.x + lens.y * lens.y + lens.z * lens.z), best = 9;
        int level = -1;
        foreach (var d in Tiles.Drawn)
        {
            _grid.Bounds(d.Tile.Key, out double x, out double y, out double z, out double rad);
            double a = PastGroundMath.AngleRad(x, y, z, lens.x / l, lens.y / l, lens.z / l) / rad;
            if (a < best) { best = a; level = PastGroundGrid.LevelOf(d.Tile.Key); }
        }
        return level;
    }
}
