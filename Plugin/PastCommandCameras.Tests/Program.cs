using System;
using Kerbcast;
using Kerbcast.Api;

static partial class Program
{
    static int failures;

    static void Check(bool cond, string msg)
    {
        Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
        if (!cond) failures++;
    }

    static bool Near(double a, double b, double tol = 1e-9) => Math.Abs(a - b) <= tol;

    static int Main()
    {
        SnapshotTests();
        LongViewTests();
        AcceptTests();
        RunTests();
        RuleTests();
        BodyTests();
        OrderTests();
        MergeTests();
        CutTests();
        MemberTests();
        PlayOutTests();
        SiteTests();
        if (failures > 0)
        {
            Console.WriteLine($"{failures} FAILED");
            return 1;
        }
        Console.WriteLine("all passed");
        return 0;
    }
}
