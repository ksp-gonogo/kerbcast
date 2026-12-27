using System;
using Kerbcast;

/*
 * Ground for a lens 22 km over a Mun-sized body, built from nothing or after
 * a jump far round it, on the frame's slice at about the Deck's cost a height.
 */
static class GroundJump
{
    private const double R = 200000, Height = 22000, UsPerHeight = 18;

    public static void Run(Action<bool, string> check, PastGroundFace[] faces, Func<double, double, double, double> hills)
    {
        foreach (bool built in new[] { false, true })
        {
            string from = built ? "after a jump" : "from nothing";
            var slow = Wait(faces, hills, built, PastGroundBudget.FrameMs);
            var fast = Wait(faces, hills, built, PastGroundBudget.For(true));
            Console.WriteLine($"     {from}: {slow.Frames} frames, {slow.Tiles} tiles on the usual slice; {fast.Frames} frames on the waiting one");
            check(slow.Usable && fast.Usable, $"jump: {from}, ground under the lens comes");
            check(slow.Holes == 0 && fast.Holes == 0 && slow.Fine && fast.Fine, $"jump: {from}, whole and as fine as Usable asks when it does");
            check(slow.Tiles <= (built ? 16 : 24), $"jump: {from}, the tiles under the lens are built first ({slow.Tiles})");
            check(fast.Frames * 2 <= slow.Frames, $"jump: {from}, the waiting slice brings it in well under half the frames ({fast.Frames} of {slow.Frames})");
            check(slow.WorstMs <= PastGroundBudget.FrameMs + 0.05 && fast.WorstMs <= PastGroundBudget.WaitingFrameMs + 0.05,
                $"jump: {from}, and no frame takes more than its slice ({slow.WorstMs:F2}, {fast.WorstMs:F2} ms)");
        }
        check(PastGroundBudget.For(false) == PastGroundBudget.FrameMs && PastGroundBudget.WaitingFrameMs <= 3 * PastGroundBudget.FrameMs,
            "budget: the usual slice unless a camera waits, and never past three of them");
    }

    private struct Result
    {
        public bool Usable, Fine;
        public int Frames, Tiles, Holes;
        public double WorstMs;
    }

    private static Result Wait(PastGroundFace[] faces, Func<double, double, double, double> hills, bool built, double budgetMs)
    {
        double clock = 0;
        var w = new World(R, 7, faces, (x, y, z) =>
        {
            clock += UsPerHeight / 1000;
            return R + 0.5 * hills(x, y, z);
        }, 3600, () => clock);
        (double, double, double) Lens(double angle)
        {
            double x = Math.Sin(angle), y = 0.2, z = Math.Cos(angle), l = Math.Sqrt(x * x + y * y + z * z);
            return w.Above((x / l, y / l, z / l), Height);
        }
        if (built)
        {
            var a = Lens(0);
            w.Tiles.Aim(a.Item1, a.Item2, a.Item3);
            w.Finish();
        }
        /* About 800 s of low orbit on. */
        var b = Lens(2.2);
        var result = new Result();
        int before = w.Tiles.ReadyCount;
        for (; result.Frames < 2000; result.Frames++)
        {
            w.Tiles.Aim(b.Item1, b.Item2, b.Item3);
            if (w.Tiles.Usable) break;
            double start = clock;
            w.Tiles.Work(budgetMs);
            result.WorstMs = Math.Max(result.WorstMs, clock - start);
        }
        result.Usable = w.Tiles.Usable;
        result.Tiles = w.Tiles.ReadyCount - before;
        result.Holes = w.Holes(out _);
        result.Fine = PastGroundMath.TileWidthM(R, w.LevelUnder(b)) <= PastGroundMath.Close * Height;
        return result;
    }
}
