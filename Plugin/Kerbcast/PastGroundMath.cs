using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* How far past ground reaches and how finely it is cut, apart from Unity so it can be tested. */
    internal static class PastGroundMath
    {
        /*
         * Tiles one ground keeps. A lens on the ground needs about 150 at the
         * lowest terrain setting and up to 2900 at the highest, near a corner
         * of the cube, where stock's quads are smallest; the rest hold the
         * path ahead. About 10 KB each, twice that over sea, and 10 KB more on
         * one drawn with the terrain's own look, and only those built take any.
         */
        public const int TileCapacity = 3600;

        /* A tile under the lens may be this many times as wide as the lens is high and still be drawn while finer ones are built: about two levels short. */
        public const double Close = 4;

        /*
         * What a body's terrain lacks for its heights to be asked for, or
         * null. Stock sets every body's height mods up once as the game loads
         * and keeps them: a sphere it has since reset, because its body is not
         * the one flown over, has only lost its quads and answers as before,
         * so whether it is started is no part of this. `modsListed` is whether
         * its list of mods is there, null when that cannot be read, `highM`
         * its height limit, set along with that list, and `sideVerts` and
         * `meshSize` how stock cuts a quad.
         */
        public static string WhyNoHeights(bool? modsListed, double radiusM, double highM, int maxLevel, int sideVerts, float meshSize)
        {
            if (modsListed == false) return "terrain never set up, it has no list of height mods";
            if (modsListed == null && highM == 0) return "terrain never set up, it has no height limit";
            if (!(radiusM > 0)) return $"terrain has no radius ({radiusM})";
            if (maxLevel < 1 || maxLevel > 20) return $"terrain detail not known (finest level {maxLevel})";
            int res = sideVerts - 1;
            return res < 2 || res % 2 != 0 || res > 254 || meshSize != 1f ? $"terrain grid not known ({sideVerts} vertices a side, size {meshSize})" : null;
        }

        /* An exception for the log, with whose code threw it: for a height, the mod that is not ready. */
        public static string Thrown(Exception ex)
        {
            var from = ex.TargetSite;
            string where = from == null ? "" : $" in {(from.DeclaringType != null ? from.DeclaringType.Name + "." : "")}{from.Name}";
            return $"{ex.GetType().Name}{where}: {ex.Message}";
        }

        public static double AngleRad(double ax, double ay, double az, double bx, double by, double bz)
        {
            double cx = ay * bz - az * by, cy = az * bx - ax * bz, cz = ax * by - ay * bx;
            return Math.Atan2(Math.Sqrt(cx * cx + cy * cy + cz * cz), ax * bx + ay * by + az * bz);
        }

        /*
         * The angle round the body to the farthest ground a lens `lensM` from
         * its centre can see: its horizon over the lowest ground, `lowM` from
         * the centre, and past that the peaks, up to `highM`, that stand above
         * it. Limits a planet pack left unusable are replaced by a plain
         * guess, which costs tiles and never cuts ground short of the horizon.
         */
        public static double ReachRad(double lensM, double lowM, double highM)
        {
            if (!(lowM > 0) || double.IsInfinity(lowM)) lowM = Math.Min(lensM, double.IsNaN(highM) || double.IsInfinity(highM) ? lensM : highM) * 0.98;
            if (!(highM >= lowM) || double.IsInfinity(highM)) highM = lowM * 1.02;
            highM = Math.Min(highM, lowM * 1.5);
            return (lensM > lowM ? Math.Acos(lowM / lensM) : 0) + Math.Acos(lowM / highM);
        }

        /* The width of a stock quad at `level`: a cube face spans a quarter of the circumference. */
        public static double TileWidthM(double radiusM, int level) => Math.PI * 0.5 * radiusM / (1L << level);

        /*
         * Whether a tile at `level`, `cells` across, takes its relief from the
         * body's normal map, `mapWidth` texels round the equator, rather than
         * from its own shape: whichever is finer, never both, or every slope
         * either holds would be lit twice as steep.
         */
        public static bool ReliefFromMap(double radiusM, int level, int cells, int mapWidth) =>
            mapWidth > 0 && TileWidthM(radiusM, level) / cells >= 2 * Math.PI * radiusM / mapWidth;

        /* Whether a height function's answer, a distance from the body's centre, can be ground at all. */
        public static bool Plausible(double heightM, double radiusM) => heightM > radiusM * 0.25 && heightM < radiusM * 4;

        /*
         * Whether the ground round a lens `altitudeM` over the datum takes the
         * terrain's own look: while it is under `belowM`, the height up to
         * which stock shows any of its terrain, where its planet fade ends.
         * `was` is the answer last time; a lens has to come LookMarginM under
         * that height to switch, so one hovering at it does not have the
         * ground built again and again.
         */
        public static bool TerrainLook(bool was, double altitudeM, double belowM)
        {
            if (double.IsNaN(altitudeM) || double.IsNaN(belowM)) return false;
            return altitudeM <= (was ? belowM : belowM - LookMarginM(belowM));
        }

        /* How far under the height TerrainLook switches at a lens has to come. */
        public static double LookMarginM(double belowM) => double.IsInfinity(belowM) ? 0 : Math.Max(500, 0.02 * Math.Abs(belowM));

        /* Heights over the ground, metres, at which a lens's height is logged as it passes, for a close-up picture to be read against how close it was drawn. */
        public static readonly double[] HeightMarksM = { 3, 10, 30, 100 };

        /* How many of HeightMarksM `heightM` is at or above, or -1 for no height. */
        public static int HeightBand(double heightM)
        {
            if (double.IsNaN(heightM)) return -1;
            int band = 0;
            while (band < HeightMarksM.Length && heightM >= HeightMarksM[band]) band++;
            return band;
        }
    }

    /*
     * Stock's rule for cutting a quad in four (PQ.UpdateSubdivision), with
     * what the live sphere was set up with: its detail distance and levels,
     * which the player's terrain setting chooses. A quad under the coarsest
     * level kept is always cut; past that, one is cut while stock's distance
     * from it to the lens is under its level's threshold. Collapsing has a
     * margin of its own in stock, which ground planned afresh for each lens
     * has no need of.
     */
    internal readonly struct PastGroundSplit
    {
        /* PQS's own defaults, for a sphere that holds none. */
        public const double StockDetailDistance = 7, StockThreshold = 1;
        public const int StockMinLevel = 3;

        public readonly double RadiusM, DetailDistance, Threshold;
        public readonly int MinLevel, MaxLevel;

        /* Values a sphere left unusable fall back to PQS's defaults. */
        public PastGroundSplit(double radiusM, double minDetailDistance, double subdivisionThreshold, int minLevel, int maxLevel)
        {
            RadiusM = radiusM;
            DetailDistance = minDetailDistance > 0 && !double.IsInfinity(minDetailDistance) ? minDetailDistance : StockDetailDistance;
            Threshold = subdivisionThreshold > 0 && !double.IsInfinity(subdivisionThreshold) ? subdivisionThreshold : StockThreshold;
            MaxLevel = maxLevel;
            MinLevel = Math.Max(0, Math.Min(minLevel, maxLevel));
        }

        /* PQS.subdivisionThresholds: metres within which a quad at `level` is cut. */
        public double ThresholdM(int level) => RadiusM * DetailDistance / Math.Pow(2, level) * Threshold;

        /*
         * PQ.gcDist: 1.3 times the distance round the body from the quad's
         * middle, at an angle `angleRad` from the lens, plus the lens's
         * height over the ground under it, less stock's angular interval,
         * which works out at a few metres.
         */
        public double DistanceM(int level, double angleRad, double heightM)
        {
            double circumference = 6.2831854820251465 * RadiusM;
            return angleRad * RadiusM * 1.3 + Math.Abs(heightM) - circumference * Math.Atan(Math.Pow(2, -level) / RadiusM);
        }

        public bool Splits(int level, double angleRad, double heightM) =>
            level < MaxLevel && (level < MinLevel || DistanceM(level, angleRad, heightM) < ThresholdM(level));
    }

    /*
     * One face of the cube stock wraps into a sphere: its outward axis and
     * the turn from a quad's own flat axes to it. Stock holds that turn as a
     * float matrix for vertices and as doubles for quad centres, each a
     * little off a true right angle, so both are kept as stock has them.
     */
    internal readonly struct PastGroundFace
    {
        public readonly int Nx, Ny, Nz, Ux, Uy, Uz, Vx, Vy, Vz;
        public readonly float Mxu, Mxv, Myu, Myv, Mzu, Mzv;
        public readonly double Dxu, Dxv, Dyu, Dyv, Dzu, Dzv;

        /* `m` and `d` are the turned flat x and z axes, row by row: xu, xv, yu, yv, zu, zv. */
        public PastGroundFace(int nx, int ny, int nz, float[] m, double[] d)
        {
            Nx = nx; Ny = ny; Nz = nz;
            Mxu = m[0]; Mxv = m[1]; Myu = m[2]; Myv = m[3]; Mzu = m[4]; Mzv = m[5];
            Dxu = d[0]; Dxv = d[1]; Dyu = d[2]; Dyv = d[3]; Dzu = d[4]; Dzv = d[5];
            Ux = (int)Math.Round(m[0]); Uy = (int)Math.Round(m[2]); Uz = (int)Math.Round(m[4]);
            Vx = (int)Math.Round(m[1]); Vy = (int)Math.Round(m[3]); Vz = (int)Math.Round(m[5]);
        }

        /* Whether the turn is the quarter or half turn stock makes, with flat x crossed with the outward axis giving flat z. */
        public bool Square =>
            Uy * Nz - Uz * Ny == Vx && Uz * Nx - Ux * Nz == Vy && Ux * Ny - Uy * Nx == Vz
            && Math.Abs(Vx) + Math.Abs(Vy) + Math.Abs(Vz) == 1
            && Math.Abs(Mxu - Ux) + Math.Abs(Myu - Uy) + Math.Abs(Mzu - Uz) + Math.Abs(Mxv - Vx) + Math.Abs(Myv - Vy) + Math.Abs(Mzv - Vz) < 1e-3;
    }

    /*
     * Stock's terrain grid: six cube faces, each cut in four again and again,
     * every quad `Res` cells across. Tiles are stock's quads, and every
     * vertex, at any level, is taken from the finest level's own arithmetic
     * (PQ.SetupQuad's matrix applied to PQS.cacheVerts, in floats), so ground
     * at the finest level has the vertices stock builds and colliders use,
     * and a vertex two levels or two faces share is one point to the last bit.
     *
     * Tile indices run up a face's flat axes from its low corner; stock's own
     * vertex order runs down from the high one.
     */
    internal sealed class PastGroundGrid
    {
        public readonly double Radius;
        public readonly int Res;
        public readonly int MaxLevel;
        private readonly PastGroundFace[] _faces;
        private readonly int _quads;
        private readonly long _side;
        private readonly float _scale;
        private readonly float _step;

        public PastGroundGrid(double radius, int res, int maxLevel, PastGroundFace[] faces)
        {
            Radius = radius;
            Res = res;
            MaxLevel = maxLevel;
            _faces = faces;
            _quads = 1 << maxLevel;
            _side = (long)res << maxLevel;
            _scale = (float)(1.0 / Math.Pow(2.0, maxLevel - 1));
            _step = 1f / res;
        }

        public static long Key(int face, int level, int x, int y) => ((long)face << 60) | ((long)level << 55) | ((long)x << 27) | (uint)y;
        public static int FaceOf(long key) => (int)(key >> 60) & 7;
        public static int LevelOf(long key) => (int)(key >> 55) & 31;
        public static int XOf(long key) => (int)(key >> 27) & 0xFFFFFFF;
        public static int YOf(long key) => (int)key & 0x7FFFFFF;

        /* The `i`th of the four tiles `key` is cut into. */
        public static long Child(long key, int i) => Key(FaceOf(key), LevelOf(key) + 1, 2 * XOf(key) + (i & 1), 2 * YOf(key) + (i >> 1));

        public static long Parent(long key) => Key(FaceOf(key), LevelOf(key) - 1, XOf(key) >> 1, YOf(key) >> 1);

        /*
         * The same-sized tile across an edge of `key`: 0 and 1 the low and
         * high sides along flat x, 2 and 3 along flat z. In whole numbers,
         * with the cube's half width as 2^level, so face edges need no care.
         */
        public long Neighbour(long key, int edge)
        {
            int level = LevelOf(key), half = 1 << level;
            int u = 2 * XOf(key) + 1 - half, v = 2 * YOf(key) + 1 - half, n = half;
            int by = (edge & 1) == 0 ? -2 : 2;
            if (edge < 2) u += by;
            else v += by;
            if (Math.Abs(u) > half)
            {
                u = u > 0 ? half : -half;
                n = half - 1;
            }
            else if (Math.Abs(v) > half)
            {
                v = v > 0 ? half : -half;
                n = half - 1;
            }
            ref readonly var f = ref _faces[FaceOf(key)];
            long x = (long)n * f.Nx + (long)u * f.Ux + (long)v * f.Vx;
            long y = (long)n * f.Ny + (long)u * f.Uy + (long)v * f.Vy;
            long z = (long)n * f.Nz + (long)u * f.Uz + (long)v * f.Vz;
            int face = FaceAt(x, y, z, half, out long a, out long b);
            return Key(face, level, (int)((a + half - 1) / 2), (int)((b + half - 1) / 2));
        }

        /* The first face the cube point lies on, and the point along its flat axes. */
        private int FaceAt(long x, long y, long z, long half, out long u, out long v)
        {
            for (int i = 0; i < 6; i++)
            {
                ref readonly var f = ref _faces[i];
                if (x * f.Nx + y * f.Ny + z * f.Nz != half) continue;
                u = x * f.Ux + y * f.Uy + z * f.Uz;
                v = x * f.Vx + y * f.Vy + z * f.Vz;
                return i;
            }
            throw new ArgumentException("not a point on the cube");
        }

        /*
         * The one name of a vertex, for the height cache: its face and place
         * on the finest level. A vertex on a face's edge takes the first face
         * that has it. One a step off the face, used only for normals, keeps
         * its own.
         */
        public long VertexKey(int face, int level, int a, int b)
        {
            long A = (long)a << (MaxLevel - level), B = (long)b << (MaxLevel - level);
            bool on = A >= 0 && A <= _side && B >= 0 && B <= _side;
            if (on && (A == 0 || A == _side || B == 0 || B == _side))
            {
                ref readonly var f = ref _faces[face];
                long u = 2 * A - _side, v = 2 * B - _side;
                face = FaceAt(_side * f.Nx + u * f.Ux + v * f.Vx, _side * f.Ny + u * f.Uy + v * f.Vy, _side * f.Nz + u * f.Uz + v * f.Vz, _side, out u, out v);
                A = (u + _side) / 2;
                B = (v + _side) / 2;
            }
            return ((long)face << 60) | ((A + _side) << 30) | (B + _side);
        }

        /* The unit direction from the body's centre of vertex (a, b) of `level`'s grid on `face`, as stock works it out. */
        public void Direction(int face, int level, int a, int b, out double x, out double y, out double z) =>
            DirectionOf(VertexKey(face, level, a, b), out x, out y, out z);

        public void DirectionOf(long vertexKey, out double x, out double y, out double z)
        {
            ref readonly var f = ref _faces[(int)(vertexKey >> 60) & 7];
            long A = ((vertexKey >> 30) & 0x3FFFFFFF) - _side, B = (vertexKey & 0x3FFFFFFF) - _side;
            int qx = QuadOf(A), qy = QuadOf(B);
            /* Stock's vertices run from +0.5 down, so index `Res` here is its 0. The casts drop any extra precision where stock stores a float. */
            float lx = (float)(0.5f - (float)(Res - (A - (long)qx * Res)) * _step);
            float lz = (float)(0.5f - (float)(Res - (B - (long)qy * Res)) * _step);
            double cu = (2.0 * qx + 1) / _quads - 1, cv = (2.0 * qy + 1) / _quads - 1;
            float tx = (float)(f.Nx + f.Dxu * cu + f.Dxv * cv);
            float ty = (float)(f.Ny + f.Dyu * cu + f.Dyv * cv);
            float tz = (float)(f.Nz + f.Dzu * cu + f.Dzv * cv);
            float gx = (float)(f.Mxu * _scale * lx + f.Mxv * _scale * lz + tx);
            float gy = (float)(f.Myu * _scale * lx + f.Myv * _scale * lz + ty);
            float gz = (float)(f.Mzu * _scale * lx + f.Mzv * _scale * lz + tz);
            x = gx; y = gy; z = gz;
            double l = Math.Sqrt(x * x + y * y + z * z);
            x /= l; y /= l; z /= l;
        }

        private int QuadOf(long index)
        {
            long q = index < 0 ? 0 : index / Res;
            return (int)Math.Min(q, _quads - 1);
        }

        /* A tile's middle direction and the angle from it to its farthest corner, which holds the whole tile. */
        public void Bounds(long key, out double x, out double y, out double z, out double angleRad)
        {
            ref readonly var f = ref _faces[FaceOf(key)];
            double w = 1.0 / (1 << LevelOf(key));
            double u = (2 * XOf(key) + 1) * w - 1, v = (2 * YOf(key) + 1) * w - 1;
            CubeDirection(f, u, v, out x, out y, out z);
            double far = 0;
            for (int i = 0; i < 4; i++)
            {
                CubeDirection(f, u + ((i & 1) == 0 ? -w : w), v + ((i & 2) == 0 ? -w : w), out double cx, out double cy, out double cz);
                far = Math.Max(far, (cx - x) * (cx - x) + (cy - y) * (cy - y) + (cz - z) * (cz - z));
            }
            angleRad = 2 * Math.Asin(Math.Sqrt(far) / 2);
        }

        private static void CubeDirection(in PastGroundFace f, double u, double v, out double x, out double y, out double z)
        {
            double l = Math.Sqrt(1 + u * u + v * v);
            x = (f.Nx + u * f.Ux + v * f.Vx) / l;
            y = (f.Ny + u * f.Uy + v * f.Vy) / l;
            z = (f.Nz + u * f.Uz + v * f.Vz) / l;
        }

        /*
         * A tile's triangles, cut along stock's diagonals, for each of the 16
         * sets of edges that meet a tile twice the size (bit per edge, as in
         * Neighbour). Along such an edge every odd vertex moves onto the one
         * before it, so both tiles draw the same edge. `res` must be even.
         */
        public static int[][] BuildIndices(int res)
        {
            var sets = new int[16][];
            int side = res + 1;
            for (int mask = 0; mask < 16; mask++)
            {
                var t = sets[mask] = new int[res * res * 6];
                int n = 0;
                for (int b = 0; b < res; b++)
                    for (int a = 0; a < res; a++)
                    {
                        t[n++] = At(a + 1, b + 1);
                        t[n++] = At(a + 1, b);
                        t[n++] = At(a, b + 1);
                        t[n++] = At(a, b + 1);
                        t[n++] = At(a + 1, b);
                        t[n++] = At(a, b);
                    }
                int At(int a, int b)
                {
                    if (((mask & 1) != 0 && a == 0) || ((mask & 2) != 0 && a == res)) b &= ~1;
                    if (((mask & 4) != 0 && b == 0) || ((mask & 8) != 0 && b == res)) a &= ~1;
                    return b * side + a;
                }
            }
            return sets;
        }
    }

    /*
     * How a body's scaled mesh lays its texture out: straight longitude and
     * latitude, from some meridian, in some direction. Found from the mesh's
     * own vertices, in the body's frame (y north), and refused when they do
     * not follow such a layout.
     */
    internal readonly struct PastGroundUv
    {
        /* The largest share of the texture a vertex may be off the layout found. */
        private const double Tolerance = 0.01;

        public readonly bool Ok;
        public readonly double U0, USign, V0, VSign;

        public PastGroundUv(double u0, double uSign, double v0, double vSign)
        {
            Ok = true;
            U0 = u0; USign = uSign; V0 = v0; VSign = vSign;
        }

        public static PastGroundUv Plain => new PastGroundUv(0, 1, 0.5, 1);

        public void At(double x, double y, double z, out double u, out double v)
        {
            u = U0 + USign * Math.Atan2(z, x) / (2 * Math.PI);
            v = V0 + VSign * Math.Asin(Math.Max(-1, Math.Min(1, y))) / Math.PI;
        }

        /* From `count` vertices, three floats each, and their two texture coordinates. Vertices near the poles, where longitude means little, are left out. */
        public static PastGroundUv Fit(float[] vertices, float[] uv, int count)
        {
            for (int s = 0; s < 4; s++)
            {
                double us = (s & 1) == 0 ? 1 : -1, vs = (s & 2) == 0 ? 1 : -1;
                double cos = 0, sin = 0, v0 = 0;
                int used = 0;
                for (int i = 0; i < count; i++)
                {
                    if (!LonLat(vertices, i, out double lon, out double lat)) continue;
                    double a = 2 * Math.PI * uv[2 * i] - us * lon;
                    cos += Math.Cos(a);
                    sin += Math.Sin(a);
                    v0 += uv[2 * i + 1] - vs * lat / Math.PI;
                    used++;
                }
                if (used < 16) return default;
                double u0 = Math.Atan2(sin, cos) / (2 * Math.PI);
                v0 /= used;
                int off = 0;
                for (int i = 0; i < count; i++)
                {
                    if (!LonLat(vertices, i, out double lon, out double lat)) continue;
                    double du = uv[2 * i] - (u0 + us * lon / (2 * Math.PI)), dv = uv[2 * i + 1] - (v0 + vs * lat / Math.PI);
                    du -= Math.Round(du);
                    if (!(Math.Abs(du) < Tolerance && Math.Abs(dv) < Tolerance)) off++;
                }
                if (off * 50 <= used) return new PastGroundUv(u0 - Math.Floor(u0), us, v0, vs);
            }
            return default;
        }

        /*
         * A mesh tangent as Unity's shaders read one, for a vertex at unit
         * direction (x, y, z) with normal n: the way u grows, turned into the
         * plane across n, and the sign w that makes cross(n, t) * w the way v
         * grows. False at a pole, where u grows no way, with some tangent
         * across n all the same.
         */
        public bool Tangent(double x, double y, double z, double nx, double ny, double nz, out double tx, out double ty, out double tz, out double w)
        {
            double r = Math.Sqrt(x * x + z * z);
            bool ok = r > 1e-9;
            double ex = ok ? -z / r * USign : 1, ey = 0, ez = ok ? x / r * USign : 0;
            double along = ex * nx + ey * ny + ez * nz;
            tx = ex - along * nx; ty = ey - along * ny; tz = ez - along * nz;
            double l = Math.Sqrt(tx * tx + ty * ty + tz * tz);
            if (!(l > 1e-9))
            {
                tx = ny; ty = -nx; tz = 0;
                l = Math.Sqrt(tx * tx + ty * ty);
                if (!(l > 1e-9)) { tx = 0; ty = nz; tz = -ny; l = Math.Sqrt(ty * ty + tz * tz); }
                ok = false;
            }
            tx /= l; ty /= l; tz /= l;
            double northX = ok ? -y * x / r * VSign : 0, northY = ok ? r * VSign : 1, northZ = ok ? -y * z / r * VSign : 0;
            double bx = ny * tz - nz * ty, by = nz * tx - nx * tz, bz = nx * ty - ny * tx;
            w = bx * northX + by * northY + bz * northZ < 0 ? -1 : 1;
            return ok;
        }

        /*
         * Whether a mesh's own tangents, four floats a vertex, are the ones
         * Tangent gives for its vertices and normals, so a normal map drawn
         * with them lights the same as on the mesh. Null when it has none.
         * Vertices near the poles are left out.
         */
        public bool? TangentsMatch(float[] vertices, float[] normals, float[] tangents, int count)
        {
            if (tangents == null || tangents.Length < 4 * count || normals == null || normals.Length < 3 * count) return null;
            int used = 0, agree = 0;
            for (int i = 0; i < count; i++)
            {
                if (!LonLat(vertices, i, out _, out _)) continue;
                double x = vertices[3 * i], y = vertices[3 * i + 1], z = vertices[3 * i + 2], l = Math.Sqrt(x * x + y * y + z * z);
                double mx = tangents[4 * i], my = tangents[4 * i + 1], mz = tangents[4 * i + 2], ml = Math.Sqrt(mx * mx + my * my + mz * mz);
                used++;
                if (!(ml > 0) || !Tangent(x / l, y / l, z / l, normals[3 * i], normals[3 * i + 1], normals[3 * i + 2], out double tx, out double ty, out double tz, out double w)) continue;
                if ((tx * mx + ty * my + tz * mz) / ml > 0.9 && w * tangents[4 * i + 3] > 0) agree++;
            }
            return used >= 16 && agree * 10 >= used * 9;
        }

        private static bool LonLat(float[] v, int i, out double lon, out double lat)
        {
            double x = v[3 * i], y = v[3 * i + 1], z = v[3 * i + 2], l = Math.Sqrt(x * x + y * y + z * z);
            lon = Math.Atan2(z, x);
            lat = l > 0 ? Math.Asin(Math.Max(-1, Math.Min(1, y / l))) : double.NaN;
            return Math.Abs(lat) < 1.4;
        }
    }

    /* A body's surface heights. Begin and End go round every run of calls and never nest; End comes after a Begin that threw too. */
    internal interface IPastGroundHeights
    {
        void Begin();
        /* Metres from the body's centre to its ground along a unit direction in the body's frame. May throw. */
        double RadiusAt(double x, double y, double z);
        /*
         * RadiusAt, also writing what the terrain's own look takes from the
         * ground there (PastGroundMesh.SurfaceStride floats) into `into` at
         * `at`, for the vertex `vertex` of the tile being built. May throw.
         */
        double SurfaceAt(double x, double y, double z, int vertex, float[] into, int at);
        void End();
    }

    /* A finished tile's vertices, `Res` + 1 squared of them, flat axis x first. The arrays are used again for the next tile. */
    internal sealed class PastGroundMesh
    {
        /* Floats a vertex in Surface. */
        public const int SurfaceStride = 13;
        public float[] Positions, Normals, Uv, SeaPositions, SeaNormals;
        /* What IPastGroundHeights.SurfaceAt gave each vertex, when HasSurface. */
        public float[] Surface;
        public bool HasSurface;
    }

    internal interface IPastGroundSink
    {
        /* `tile` is ready to draw. Copy what is needed from `mesh`, and forget what was last built in the same Slot. */
        void Built(PastGroundTile tile, PastGroundMesh mesh);
    }

    /* One stock quad's worth of ground. Vertices are relative to (X, Y, Z), in the body's frame. */
    internal sealed class PastGroundTile
    {
        public int Slot;
        public long Key;
        public double X, Y, Z;
        /* Lowest and highest ground, from datum. */
        public double MinHeight, MaxHeight;
        public bool HasSea;
        /* Built with SurfaceAt, for the terrain's own look. */
        public bool Surface;
        internal bool Ready;
        internal int LensStamp;
        internal int PathGen;
        internal int PathIndex;
        internal long LastUse;
    }

    internal struct PastGroundDraw
    {
        public PastGroundTile Tile;
        /* Which index set (PastGroundGrid.BuildIndices) joins it to its neighbours. */
        public int Stitch;
    }

    /*
     * Heights already asked for, so tiles that share edges, sit inside one
     * another or are built again cost no second call. Two tables: when the
     * newer fills, it becomes the older and the older is emptied, so what is
     * still used stays and nothing is allocated.
     */
    internal sealed class PastGroundHeightCache
    {
        private readonly int _mask;
        private long[] _keys, _oldKeys;
        private double[] _values, _oldValues;
        private int _count;

        public PastGroundHeightCache(int bits)
        {
            int size = 1 << bits;
            _mask = size - 1;
            _keys = new long[size];
            _oldKeys = new long[size];
            _values = new double[size];
            _oldValues = new double[size];
        }

        public void Clear()
        {
            Array.Clear(_keys, 0, _keys.Length);
            Array.Clear(_oldKeys, 0, _oldKeys.Length);
            _count = 0;
        }

        public bool TryGet(long key, out double value)
        {
            key++;
            int i = Find(_keys, key);
            if (_keys[i] == key)
            {
                value = _values[i];
                return true;
            }
            int o = Find(_oldKeys, key);
            value = _oldValues[o];
            if (_oldKeys[o] != key) return false;
            Add(key - 1, value);
            return true;
        }

        public void Add(long key, double value)
        {
            if (_count * 5 >= _keys.Length * 3)
            {
                (_keys, _oldKeys) = (_oldKeys, _keys);
                (_values, _oldValues) = (_oldValues, _values);
                Array.Clear(_keys, 0, _keys.Length);
                _count = 0;
            }
            key++;
            int i = Find(_keys, key);
            if (_keys[i] != key) _count++;
            _keys[i] = key;
            _values[i] = value;
        }

        private int Find(long[] keys, long key)
        {
            ulong h = (ulong)key * 0x9E3779B97F4A7C15UL;
            int i = (int)(h >> 32) & _mask;
            while (keys[i] != 0 && keys[i] != key) i = (i + 1) & _mask;
            return i;
        }
    }

    /*
     * The ground round a lens: which tiles it needs, building them a slice at
     * a time, and which of the ready ones to draw. Tiles are cut finer toward
     * the lens and never differ by more than one level across an edge, so
     * they lie in rings round it that join without gaps. A tile gives way to
     * its four parts only when all four are ready, so what is drawn is whole
     * from the moment the six coarsest tiles are built, and sharpens from
     * there. All positions are metres in the body's own frame.
     */
    internal sealed class PastGroundTiles
    {
        private struct Node
        {
            public long Key;
            public bool Split;
            public bool Seen;
            /* The angle from the lens to the nearest the tile can be, negative over it, its bounds' half width, and the angle to its middle. */
            public double Gap, Half, Angle;
        }

        private readonly int _res, _verts, _skirt;
        private readonly IPastGroundSink _sink;
        private readonly Func<double> _clockMs;
        private readonly PastGroundHeightCache _cache = new PastGroundHeightCache(17);
        private readonly PastGroundMesh _mesh;
        private readonly double[] _px, _py, _pz;
        private readonly double[] _dx, _dy, _dz;

        private readonly PastGroundTile[] _slots;
        private readonly Stack<PastGroundTile> _free;
        private readonly Dictionary<long, PastGroundTile> _tiles;
        private readonly Node[] _parts = new Node[4];
        private readonly HashSet<long> _exists = new HashSet<long>();
        private readonly List<Node> _nodes = new List<Node>(1024);
        private readonly List<long> _wanted = new List<long>(1024);
        private readonly List<long> _pathWanted = new List<long>(1024);

        private PastGroundGrid _grid;
        private IPastGroundHeights _heights;
        private int _open;
        private double _low, _high;
        private bool _sea;
        private PastGroundUv _uv;
        private int _surfaceFrom = int.MaxValue;
        private PastGroundSplit _split;

        private double _lx, _ly, _lz;
        private bool _aimed;
        private double _moved;
        private int _wantedCursor, _lensStamp, _wantedLeaves;
        private bool _stale;
        private long _use;

        private double[] _path = new double[0];
        private int _pathCount, _pathGen, _pathAt, _pathCursor, _pathTileCursor;
        private bool _pathPlanned, _pathFull;

        private PastGroundTile _building;
        private int _cursor;

        public PastGroundTiles(int res, int capacity, IPastGroundSink sink, Func<double> clockMs)
        {
            _res = res;
            _verts = (res + 1) * (res + 1);
            _skirt = res + 3;
            _sink = sink;
            _clockMs = clockMs;
            int s = _skirt * _skirt;
            _px = new double[s]; _py = new double[s]; _pz = new double[s];
            _dx = new double[s]; _dy = new double[s]; _dz = new double[s];
            _mesh = new PastGroundMesh
            {
                Positions = new float[3 * _verts],
                Normals = new float[3 * _verts],
                Uv = new float[2 * _verts],
                SeaPositions = new float[3 * _verts],
                SeaNormals = new float[3 * _verts],
                Surface = new float[PastGroundMesh.SurfaceStride * _verts],
            };
            _slots = new PastGroundTile[capacity];
            _free = new Stack<PastGroundTile>(capacity);
            _tiles = new Dictionary<long, PastGroundTile>(capacity);
            for (int i = capacity - 1; i >= 0; i--) _free.Push(_slots[i] = new PastGroundTile { Slot = i });
        }

        /* What to draw for the lens as last aimed. */
        public readonly List<PastGroundDraw> Drawn = new List<PastGroundDraw>(512);

        /* Whether the ring nearest the lens is drawn at the detail it calls for. */
        public bool NearReady { get; private set; }

        /*
         * Whether what is drawn under the lens can stand for the ground there:
         * its tiles no wider than Close times the lens's height, or stock's
         * finest. Coarser ones can be hundreds of metres off, over the lens
         * itself or far under a craft standing on the ground.
         */
        public bool Usable { get; private set; }

        /* Whether all of the ground the lens can see is. */
        public bool Complete { get; private set; }

        /* Why there is no ground, once a height has come back unusable. Stays until Reset. */
        public string Failure { get; private set; }

        /* How many of the path's positions, from its start, are fully built. */
        public int PreparedCount => _pathCursor;

        public int WantedCount => _wanted.Count;
        public int ReadyCount => _tiles.Count - (_building != null && !_building.Ready ? 1 : 0);

        /* The lens's direction from the body's centre, and the angle round the body its ground reaches. */
        public double LensX { get; private set; }
        public double LensY { get; private set; }
        public double LensZ { get; private set; }
        public double Reach { get; private set; }

        /* Heights asked of the body since Reset, and the time they and their tiles took. */
        public long Samples { get; private set; }
        public double WorkMs { get; private set; }

        /*
         * The time spent building since the ground last began again, at Reset
         * or when SurfaceFrom changed, and the most of it any one Work took:
         * what a rebuild cost in all, and in its worst frame.
         */
        public double RebuildMs { get; private set; }
        public double RebuildWorstMs { get; private set; }

        /* Tiles from this level on are built with SurfaceAt. */
        public int SurfaceFrom => _surfaceFrom;

        /* How tiles are cut, as given to Reset. */
        public PastGroundSplit Split => _split;

        /* How many of the tiles drawn are not yet built as SurfaceFrom asks: they show as they were until they are. */
        public int Unstyled { get; private set; }

        /*
         * Starts on a body, dropping everything built. `low` and `high` bound
         * its ground's distance from the centre. Tiles from level
         * `surfaceFrom` on are built with SurfaceAt. Tiles are cut as `split`
         * says, PQS's defaults when there is none.
         */
        public void Reset(PastGroundGrid grid, IPastGroundHeights heights, double low, double high, bool sea, PastGroundUv uv, int surfaceFrom = int.MaxValue,
            PastGroundSplit? split = null)
        {
            _surfaceFrom = surfaceFrom;
            _split = split ?? new PastGroundSplit(grid.Radius, PastGroundSplit.StockDetailDistance, PastGroundSplit.StockThreshold, PastGroundSplit.StockMinLevel, grid.MaxLevel);
            if (grid.Res != _res) throw new ArgumentException("grid cut differently from its tiles");
            _grid = grid;
            _heights = heights;
            _low = sea ? Math.Max(low, grid.Radius) : Math.Min(low, grid.Radius);
            _high = high;
            _sea = sea;
            _uv = uv;
            _cache.Clear();
            Failure = null;
            Samples = 0;
            WorkMs = RebuildMs = RebuildWorstMs = 0;
            Unstyled = 0;
            DropAll();
            _pathCount = _pathCursor = 0;
        }

        /*
         * Has tiles from `level` on built with SurfaceAt, and the rest
         * without, from now on. Tiles built the other way are built again in
         * the order the lens wants them, each drawn as it was until its
         * replacement is done, so nothing goes missing meanwhile.
         */
        public void SetSurfaceFrom(int level)
        {
            if (level == _surfaceFrom) return;
            _surfaceFrom = level;
            RebuildMs = RebuildWorstMs = 0;
            _wantedCursor = 0;
            _pathPlanned = false;
            _pathFull = false;
            _stale = true;
        }

        private bool Styled(PastGroundTile tile) => tile.Surface == PastGroundGrid.LevelOf(tile.Key) >= _surfaceFrom && !ReferenceEquals(tile, _building);

        private void DropAll()
        {
            _building = null;
            foreach (var tile in _tiles.Values)
            {
                tile.Ready = false;
                _free.Push(tile);
            }
            _tiles.Clear();
            _wanted.Clear();
            Drawn.Clear();
            _aimed = false;
            _pathPlanned = false;
            NearReady = Complete = Usable = false;
            Unstyled = 0;
        }

        /*
         * Readies the height source for a run of heights, Close putting it
         * back. The path is planned while tiles are being built, so these
         * nest, and the source, which notes how it found the live terrain, is
         * told only of the outermost pair. False when it cannot be readied.
         */
        private bool Open()
        {
            if (_open++ > 0) return true;
            try
            {
                _heights.Begin();
                return true;
            }
            catch (Exception ex)
            {
                Close();
                return Fail($"heights could not be readied, {PastGroundMath.Thrown(ex)}");
            }
        }

        private void Close()
        {
            if (--_open == 0) _heights.End();
        }

        private bool Fail(string why)
        {
            DropAll();
            Failure = why;
            return false;
        }

        /* Puts the lens at a point and settles what to draw for it. Cheap while it has hardly moved and nothing new is built. */
        public void Aim(double x, double y, double z)
        {
            if (_grid == null || Failure != null) return;
            double l = Math.Sqrt(x * x + y * y + z * z);
            if (!(l > 0) || double.IsInfinity(l))
            {
                Drawn.Clear();
                NearReady = Complete = Usable = false;
                _aimed = false;
                return;
            }
            double ex = x - _lx, ey = y - _ly, ez = z - _lz;
            if (!_aimed || ex * ex + ey * ey + ez * ez > _moved * _moved)
            {
                _lx = x; _ly = y; _lz = z;
                if (!Plan(x, y, z, _wanted, out _wantedLeaves, out double above)) return;
                LensX = x / l; LensY = y / l; LensZ = z / l;
                Reach = _planReach;
                _aimed = true;
                _moved = 0.02 * (above + PastGroundMath.TileWidthM(_grid.Radius, _grid.MaxLevel));
                _wantedCursor = 0;
                _stale = true;
            }
            FollowPath(x, y, z);
            Refresh();
        }

        /*
         * Settles what to draw for a lens near where the ground was last
         * aimed, without aiming it again: for a camera sharing ground its
         * lead has aimed. Aims at `x, y, z` only if it never was.
         */
        public void Settle(double x, double y, double z)
        {
            if (_aimed) Refresh();
            else Aim(x, y, z);
        }

        /* Settles what to draw again if tiles have been built since. */
        public void Refresh()
        {
            if (!_aimed || !_stale || Failure != null) return;
            _stale = false;
            _lensStamp++;
            _use++;
            for (int i = 0; i < _wanted.Count; i++)
                if (_tiles.TryGetValue(_wanted[i], out var tile)) Touch(tile);

            Drawn.Clear();
            NearReady = Complete = Usable = false;
            for (int f = 0; f < 6; f++)
                if (!ReadyAt(PastGroundGrid.Key(f, 0, 0, 0))) return;
            Select(LensX, LensY, LensZ, _planHeight, Reach, true);
            int ring = 0, full = 0, unstyled = 0;
            bool usable = true;
            for (int i = 0; i < _nodes.Count; i++)
            {
                var node = _nodes[i];
                if (node.Split || !node.Seen) continue;
                var tile = _tiles[node.Key];
                Touch(tile);
                int stitch = 0;
                for (int e = 0; e < 4; e++)
                    if (!_exists.Contains(_grid.Neighbour(node.Key, e))) stitch |= 1 << e;
                Drawn.Add(new PastGroundDraw { Tile = tile, Stitch = stitch });
                if (!Styled(tile)) unstyled++;
                if (_leaves.Contains(node.Key)) full++;
                if (_ring.Contains(node.Key)) ring++;
                usable &= node.Gap > 0 || Fits(node, PastGroundGrid.LevelOf(node.Key), _planAbove);
            }
            Usable = usable;
            Unstyled = unstyled;
            Complete = full == _wantedLeaves && Drawn.Count == full;
            NearReady = ring == _ring.Count;
        }

        private void Touch(PastGroundTile tile)
        {
            tile.LensStamp = _lensStamp;
            tile.LastUse = _use;
        }

        private bool ReadyAt(long key) => _tiles.TryGetValue(key, out var tile) && tile.Ready;

        /* The lens's wanted leaves, those of them in its nearest ring, and room to work out the building order. */
        private readonly HashSet<long> _leaves = new HashSet<long>();
        private readonly HashSet<long> _ring = new HashSet<long>();
        private readonly HashSet<long> _first = new HashSet<long>();
        private readonly HashSet<long> _soonest = new HashSet<long>();
       
        private readonly HashSet<long> _cutFirst = new HashSet<long>();
        /* `_planHeight` is the lens's height over the ground under it as stock takes it, with no sea. */
        private double _planReach, _planAbove, _planHeight;

        /* The tiles a lens at a point wants, in the order to build them. False when the ground there has no usable height. */
        private bool Plan(double x, double y, double z, List<long> wanted, out int leaves, out double above)
        {
            leaves = 0;
            int finest = 0;
            above = 0;
            double l = Math.Sqrt(x * x + y * y + z * z), ground;
            if (!Open()) return false;
            try
            {
                if (!Sample(x / l, y / l, z / l, out ground)) return false;
            }
            finally
            {
                Close();
            }
            double height = l - ground;
            if (_sea) ground = Math.Max(ground, _grid.Radius);
            above = Math.Max(0, l - ground);
            double reach = PastGroundMath.ReachRad(l, _low, _high);
            Select(x / l, y / l, z / l, height, reach, false);
            bool lens = ReferenceEquals(wanted, _wanted);
            if (lens)
            {
                _planReach = reach;
                _planAbove = above;
                _planHeight = height;
                _leaves.Clear();
                _ring.Clear();
            }
            for (int i = 0; i < _nodes.Count; i++)
            {
                if (!_nodes[i].Seen || _nodes[i].Split) continue;
                leaves++;
                finest = Math.Max(finest, PastGroundGrid.LevelOf(_nodes[i].Key));
                if (lens) _leaves.Add(_nodes[i].Key);
            }
            Order(wanted, finest, lens, above);
            return true;
        }

        /*
         * Lists the tiles in `_nodes` to build: first the fewest that make
         * the ground under the lens Usable, then all the nearest ring needs
         * to be drawn, then the rest, each coarse before fine. The ring is
         * the finest tiles no farther from the lens than half their width.
         * For one to show, its parent must be cut, so must the parent's own
         * parent and those of the tiles beside it, and so on up.
         */
        private void Order(List<long> wanted, int finest, bool lens, double above)
        {
            _soonest.Clear();
            _cutFirst.Clear();
            int usable = lens ? UsableLevel(above) : 0;
            if (usable > 0)
                for (int i = 0; i < _nodes.Count; i++)
                    if (_nodes[i].Gap <= 0 && PastGroundGrid.LevelOf(_nodes[i].Key) < usable) _cutFirst.Add(_nodes[i].Key);
            Needed(_soonest);
            _cutFirst.Clear();
            _first.Clear();
            for (int i = 0; i < _nodes.Count; i++)
            {
                var node = _nodes[i];
                if (!node.Seen || node.Split || node.Gap > node.Half || PastGroundGrid.LevelOf(node.Key) != finest) continue;
                _first.Add(node.Key);
                if (lens) _ring.Add(node.Key);
                if (finest > 0) _cutFirst.Add(PastGroundGrid.Parent(node.Key));
            }
            Needed(_first);
            wanted.Clear();
            for (int pass = 0; pass < 3; pass++)
                for (int i = 0; i < _nodes.Count; i++)
                {
                    long key = _nodes[i].Key;
                    int of = PastGroundGrid.LevelOf(key) == 0 || _soonest.Contains(key) ? 0 : _first.Contains(key) ? 1 : 2;
                    if (_nodes[i].Seen && of == pass) wanted.Add(key);
                }
        }

        /* Adds to `into` the tiles in `_cutFirst` and their parts, and all that cutting them needs, emptying nothing. */
        private void Needed(HashSet<long> into)
        {
            for (int i = _nodes.Count - 1; i >= 0; i--)
            {
                long key = _nodes[i].Key;
                if (!_cutFirst.Contains(key)) continue;
                into.Add(key);
                for (int c = 0; c < 4; c++) into.Add(PastGroundGrid.Child(key, c));
                if (PastGroundGrid.LevelOf(key) == 0) continue;
                _cutFirst.Add(PastGroundGrid.Parent(key));
                for (int e = 0; e < 4; e++) _cutFirst.Add(PastGroundGrid.Parent(_grid.Neighbour(key, e)));
            }
        }

        /*
         * The coarsest level at which every planned tile that may be under
         * a lens `above` metres over its ground passes Refresh's test for
         * Usable, or 0 when no level does.
         */
        private int UsableLevel(double above)
        {
            int levels = _grid.MaxLevel + 1;
            ulong over = 0, unfit = 0;
            for (int i = 0; i < _nodes.Count; i++)
            {
                var node = _nodes[i];
                if (node.Gap > 0) continue;
                int level = PastGroundGrid.LevelOf(node.Key);
                if (level >= levels || level >= 64) continue;
                over |= 1UL << level;
                if (!Fits(node, level, above)) unfit |= 1UL << level;
            }
            for (int level = 0; level < levels && level < 64; level++)
                if ((over & (1UL << level)) != 0 && (unfit & (1UL << level)) == 0) return level;
            return 0;
        }

        /* Refresh's test: a tile under the lens can stand for the ground there. */
        private bool Fits(Node node, int level, double above) =>
            level == _grid.MaxLevel || Math.Sqrt(2) * node.Half * _grid.Radius <= PastGroundMath.Close * above;

        /*
         * Fills `_nodes`, level by level, with the tiles a lens in a unit
         * direction, `height` metres over its ground, calls for: those
         * stock's rule (PastGroundSplit) cuts. A tile is cut only when the tiles across its four edges are there at its own
         * size, which keeps neighbours within one level; with `readyOnly`,
         * also only when the parts it would show are built. Tiles past the
         * reach are cut too, unseen and never built, so ground at the rim is
         * not held coarse by them. The coarsest six always count as seen,
         * since every fallback rests on them.
         */
        private void Select(double lx, double ly, double lz, double height, double reach, bool readyOnly)
        {
            _nodes.Clear();
            _exists.Clear();
            for (int f = 0; f < 6; f++) Push(At(PastGroundGrid.Key(f, 0, 0, 0), lx, ly, lz, Math.PI));
            for (int i = 0; i < _nodes.Count; i++)
            {
                var node = _nodes[i];
                int level = PastGroundGrid.LevelOf(node.Key);
                if (level >= _grid.MaxLevel || !_split.Splits(level, node.Angle, height)) continue;
                bool cut = true;
                for (int e = 0; e < 4 && cut; e++) cut = _exists.Contains(_grid.Neighbour(node.Key, e));
                if (!cut) continue;
                for (int c = 0; c < 4; c++)
                {
                    _parts[c] = At(PastGroundGrid.Child(node.Key, c), lx, ly, lz, reach);
                    if (readyOnly && _parts[c].Seen) cut &= ReadyAt(_parts[c].Key);
                }
                if (!cut) continue;
                node.Split = true;
                _nodes[i] = node;
                for (int c = 0; c < 4; c++) Push(_parts[c]);
            }
        }

        private void Push(Node node)
        {
            _nodes.Add(node);
            _exists.Add(node.Key);
        }

        private Node At(long key, double lx, double ly, double lz, double reach)
        {
            _grid.Bounds(key, out double x, out double y, out double z, out double half);
            double angle = PastGroundMath.AngleRad(x, y, z, lx, ly, lz), gap = angle - half;
            return new Node { Key = key, Gap = gap, Half = half, Angle = angle, Seen = gap <= reach };
        }

        /*
         * Sets the positions the lens will pass through, in order, to build
         * for once its present ground is done. `path` holds three numbers a
         * position and is copied. Replaces the path before, keeping whatever
         * is built.
         */
        public void PreparePath(double[] path, int count)
        {
            if (_path.Length < 3 * count) _path = new double[3 * count];
            Array.Copy(path, _path, 3 * count);
            _pathCount = count;
            _pathGen++;
            _pathAt = _pathCursor = 0;
            _pathPlanned = _pathFull = false;
        }

        /* Moves along the path with the lens, so tiles only positions behind it needed can be used again. */
        private void FollowPath(double x, double y, double z)
        {
            int was = _pathAt;
            while (_pathAt + 1 < _pathCount && PathDistance(_pathAt + 1, x, y, z) <= PathDistance(_pathAt, x, y, z)) _pathAt++;
            if (_pathAt != was) _pathFull = false;
        }

        private double PathDistance(int i, double x, double y, double z)
        {
            double dx = _path[3 * i] - x, dy = _path[3 * i + 1] - y, dz = _path[3 * i + 2] - z;
            return dx * dx + dy * dy + dz * dz;
        }

        /* Builds for up to `budgetMs`: the lens's ground first, then the path's. Past the budget by one height and one tile's hand-over at most. */
        public void Work(double budgetMs)
        {
            if (_grid == null || Failure != null) return;
            double start = _clockMs(), until = start + budgetMs;
            if (!Open()) return;
            try
            {
                while (_clockMs() < until)
                {
                    if (_building == null && !Next()) break;
                    if (_building != null && !Step(until)) break;
                }
            }
            finally
            {
                Close();
                double spent = _clockMs() - start;
                WorkMs += spent;
                RebuildMs += spent;
                RebuildWorstMs = Math.Max(RebuildWorstMs, spent);
            }
        }

        /* Picks the next tile to build. False when there is nothing to do; true with no tile when it only moved on. */
        private bool Next()
        {
            if (_aimed)
                for (; _wantedCursor < _wanted.Count; _wantedCursor++)
                {
                    if (!_tiles.TryGetValue(_wanted[_wantedCursor], out var had)) return Start(_wanted[_wantedCursor], true);
                    if (had.Ready && !Styled(had)) return Rebuild(had);
                }
            if (_pathCursor >= _pathCount || _pathFull) return false;
            if (!_pathPlanned)
            {
                int at = 3 * _pathCursor;
                double x = _path[at], y = _path[at + 1], z = _path[at + 2], l = x * x + y * y + z * z;
                if (!(l > 0) || double.IsInfinity(l))
                {
                    _pathCursor++;
                    return true;
                }
                if (!Plan(x, y, z, _pathWanted, out _, out _)) return false;
                _pathPlanned = true;
                _pathTileCursor = 0;
            }
            for (; _pathTileCursor < _pathWanted.Count; _pathTileCursor++)
            {
                if (!_tiles.TryGetValue(_pathWanted[_pathTileCursor], out var tile))
                {
                    if (Start(_pathWanted[_pathTileCursor], false)) return true;
                    _pathFull = true;
                    return false;
                }
                if (tile.Ready && !Styled(tile)) return Rebuild(tile);
                tile.PathGen = _pathGen;
                tile.PathIndex = _pathCursor;
            }
            _pathPlanned = false;
            _pathCursor++;
            return true;
        }

        private bool Start(long key, bool forLens)
        {
            var tile = _free.Count > 0 ? _free.Pop() : Evict(forLens);
            if (tile == null) return false;
            tile.Key = key;
            tile.Ready = false;
            tile.Surface = PastGroundGrid.LevelOf(key) >= _surfaceFrom;
            tile.LensStamp = forLens ? _lensStamp : 0;
            tile.PathGen = forLens ? 0 : _pathGen;
            tile.PathIndex = _pathCursor;
            tile.LastUse = _use;
            _tiles.Add(key, tile);
            _grid.Bounds(key, out double x, out double y, out double z, out _);
            tile.X = x * _grid.Radius;
            tile.Y = y * _grid.Radius;
            tile.Z = z * _grid.Radius;
            _building = tile;
            _cursor = 0;
            return true;
        }

        /* Builds a ready tile again in its own slot, as SurfaceFrom now asks. It stays ready, and is drawn as it was, until Finish hands the new one over. */
        private bool Rebuild(PastGroundTile tile)
        {
            tile.Surface = PastGroundGrid.LevelOf(tile.Key) >= _surfaceFrom;
            _building = tile;
            _cursor = 0;
            return true;
        }

        /*
         * The tile longest unused, never one the lens has now. Tiles the path
         * ahead needs are given up only to the lens, the farthest ahead first,
         * and the path is taken up again from there.
         */
        private PastGroundTile Evict(bool forLens)
        {
            PastGroundTile best = null, ahead = null;
            for (int i = 0; i < _slots.Length; i++)
            {
                var tile = _slots[i];
                if (tile.LensStamp == _lensStamp && _aimed) continue;
                if (tile.PathGen == _pathGen && tile.PathIndex >= _pathAt && _pathCount > 0)
                {
                    if (ahead == null || tile.PathIndex > ahead.PathIndex) ahead = tile;
                }
                else if (best == null || tile.LastUse < best.LastUse) best = tile;
            }
            if (best == null && forLens && ahead != null)
            {
                best = ahead;
                if (ahead.PathIndex < _pathCursor) _pathCursor = ahead.PathIndex;
                _pathPlanned = false;
                _pathFull = true;
            }
            if (best != null)
            {
                _tiles.Remove(best.Key);
                best.Ready = false;
            }
            return best;
        }

        /* With `vertex` of the tile being built not -1, by SurfaceAt into the mesh's Surface. */
        private bool Sample(double x, double y, double z, out double height, int vertex = -1)
        {
            height = 0;
            try
            {
                Samples++;
                height = vertex < 0 ? _heights.RadiusAt(x, y, z) : _heights.SurfaceAt(x, y, z, vertex, _mesh.Surface, PastGroundMesh.SurfaceStride * vertex);
            }
            catch (Exception ex)
            {
                return Fail($"height threw {PastGroundMath.Thrown(ex)}");
            }
            return PastGroundMath.Plausible(height, _grid.Radius) || Fail($"unusable height {height}");
        }

        /* Carries on with the tile being built. False when the budget runs out first or its heights are unusable. */
        private bool Step(double until)
        {
            var tile = _building;
            int face = PastGroundGrid.FaceOf(tile.Key), level = PastGroundGrid.LevelOf(tile.Key);
            int x0 = PastGroundGrid.XOf(tile.Key) * _res - 1, y0 = PastGroundGrid.YOf(tile.Key) * _res - 1;
            int last = _skirt - 1;
            for (; _cursor < _px.Length; _cursor++)
            {
                int a = _cursor % _skirt, b = _cursor / _skirt;
                /* The skirt is there for normals, which never look at its corners. */
                if ((a == 0 || a == last) && (b == 0 || b == last)) continue;
                long key = _grid.VertexKey(face, level, x0 + a, y0 + b);
                _grid.DirectionOf(key, out double x, out double y, out double z);
                /* The skirt is for normals alone, and has no look of its own. */
                int vertex = tile.Surface && a > 0 && a < last && b > 0 && b < last ? (b - 1) * (_res + 1) + a - 1 : -1;
                if (vertex >= 0 || !_cache.TryGet(key, out double r))
                {
                    if (_clockMs() >= until) return false;
                    if (!Sample(x, y, z, out r, vertex)) return false;
                    _cache.Add(key, r);
                }
                _dx[_cursor] = x; _dy[_cursor] = y; _dz[_cursor] = z;
                _px[_cursor] = x * r; _py[_cursor] = y * r; _pz[_cursor] = z * r;
            }
            Finish(tile);
            return true;
        }

        /* Squared distance off the axis, as a share of the radius, within which a vertex is the pole: well under a vertex step, well over float rounding. */
        private const double PoleSq = 1e-12;

        private void Finish(PastGroundTile tile)
        {
            double radius = _grid.Radius, min = double.MaxValue, max = double.MinValue;
            _uv.At(tile.X / radius, tile.Y / radius, tile.Z / radius, out double uMid, out _);
            for (int b = 0, i = 0; b <= _res; b++)
                for (int a = 0; a <= _res; a++, i++)
                {
                    int s = (b + 1) * _skirt + a + 1;
                    double dx = _dx[s], dy = _dy[s], dz = _dz[s];
                    double h = _px[s] * dx + _py[s] * dy + _pz[s] * dz - radius;
                    min = Math.Min(min, h);
                    max = Math.Max(max, h);
                    Put(_mesh.Positions, i, _px[s] - tile.X, _py[s] - tile.Y, _pz[s] - tile.Z);
                    Put(_mesh.SeaPositions, i, dx * radius - tile.X, dy * radius - tile.Y, dz * radius - tile.Z);
                    Put(_mesh.SeaNormals, i, dx, dy, dz);

                    double ax = _px[s + 1] - _px[s - 1], ay = _py[s + 1] - _py[s - 1], az = _pz[s + 1] - _pz[s - 1];
                    double bx = _px[s + _skirt] - _px[s - _skirt], by = _py[s + _skirt] - _py[s - _skirt], bz = _pz[s + _skirt] - _pz[s - _skirt];
                    double nx = by * az - bz * ay, ny = bz * ax - bx * az, nz = bx * ay - by * ax;
                    double l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (l > 0) Put(_mesh.Normals, i, nx / l, ny / l, nz / l);
                    else Put(_mesh.Normals, i, dx, dy, dz);

                    _uv.At(dx, dy, dz, out double u, out double v);
                    /* A pole has no longitude of its own; it takes the tile's. */
                    if (dx * dx + dz * dz < PoleSq) u = uMid;
                    u -= Math.Round(u - uMid);
                    _mesh.Uv[2 * i] = (float)u;
                    _mesh.Uv[2 * i + 1] = (float)v;
                }
            tile.MinHeight = min;
            tile.MaxHeight = max;
            tile.HasSea = _sea && min < 0;
            tile.Ready = true;
            _mesh.HasSurface = tile.Surface;
            _building = null;
            _stale = true;
            _sink.Built(tile, _mesh);
        }

        private static void Put(float[] into, int i, double x, double y, double z)
        {
            into[3 * i] = (float)x;
            into[3 * i + 1] = (float)y;
            into[3 * i + 2] = (float)z;
        }
    }
}
