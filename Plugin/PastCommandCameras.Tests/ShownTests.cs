using Kerbcast;
using Kerbcast.Api;

static partial class Program
{
    static ShownTime Clock(double at, double shown, double rate = 1, bool restart = false) =>
        new ShownTime { AtUt = at, ShownUt = shown, Rate = rate, NotAfterUt = double.PositiveInfinity, Restart = restart };

    static void AcceptTests()
    {
        var store = new WorldModelStore(null, _ => { });
        var commandLock = new CommandLock(store, null);
        var epoch = new CaptureEpoch();
        var times = new ShownTimes(() => epoch.Value);
        commandLock.Take("modA", LockOptions.None, null, 0);
        Check(times.Set(commandLock, 7, ShownCamera.Command, true, Clock(1000, 900, restart: true), "modA", 0) == ShownTimeResult.Ok,
            "accept: a command camera takes a clock");
        Check(times.TryShown(7, 1010, out double ut) && Near(ut, 910), "accept: and shows the instant it gives");
        Check(times.RestartsOf(7, out double rate) > 0 && rate == 1, "accept: a restart is counted, and the clock's rate read back");
        var f = times.Next(7, 1020, false);
        Check(f.Step == ShownStep.Draw && Near(f.Ut, 920), "accept: a command camera's capture draws the recorded instant");
        Check(times.Set(commandLock, 7, ShownCamera.Command, false, Clock(1000, 900), "modA", 0) == ShownTimeResult.NoLightSpeed,
            "accept: with no light speed it is refused, as for a part camera");
        Check(times.Set(commandLock, 7, ShownCamera.Command, true, Clock(1000, 900), "modB", 0) == ShownTimeResult.NotLockHolder,
            "accept: only the holder sets one");
        Check(times.Set(commandLock, 8, ShownCamera.Other, true, Clock(1000, 900), "modA", 0) == ShownTimeResult.NotSupported,
            "accept: a camera that shows only the present still refuses");
        Check(!times.RefusesPresent(9, 1000, false), "accept: a command camera never told anything shows the present, withheld or not");
    }

    static void RunTests()
    {
        var run = new ShownRun();
        Check(run.Step(1000, 1000, false, 0, 1), "run: the first solve starts afresh");
        Check(!run.Step(1000.02, 1000.02, false, 0, 1), "run: the present runs on");
        Check(run.Step(900, 1000.04, true, 1, 1), "run: moving to an earlier instant starts afresh");
        Check(!run.Step(900.02, 1000.06, true, 1, 1), "run: an instant moving on with the present runs on");
        Check(!run.Step(905, 1005.06, true, 1, 1), "run: under warp it moves on as far as the present did");
        Check(!run.Step(905, 1005.08, true, 1, 1), "run: a held instant runs on");
        Check(run.Step(904, 1005.1, true, 1, 1), "run: an instant that went back starts afresh");
        Check(run.Step(950, 1005.12, true, 1, 1), "run: one that jumped ahead starts afresh");
        Check(run.Step(950.02, 1005.14, true, 2, 1), "run: a restart starts afresh");
        Check(!run.Step(950.1, 1005.18, true, 2, 2), "run: a faster clock carries its instant further and runs on");
        Check(run.Step(1005.2, 1005.2, false, 2, 1), "run: back to the present starts afresh");
    }

    static void RuleTests()
    {
        Check(ShownCommandRules.Undrawn(false, 0, 900, true, true) == UndrawnReason.NoLightSpeed, "rules: no light speed");
        Check(ShownCommandRules.Undrawn(true, 950, 900, true, true) == UndrawnReason.NoRecord, "rules: an instant before the history's floor has no record");
        Check(ShownCommandRules.Undrawn(true, 800, 900, false, true) == UndrawnReason.NoRecord,
            "rules: no record when what the camera knew then was not kept, rather than drawing the present");
        Check(ShownCommandRules.Undrawn(true, 800, 900, true, false) == UndrawnReason.NoRecord, "rules: no record when the lens's craft was not recorded then");
        Check(ShownCommandRules.Undrawn(true, double.NegativeInfinity, 900, true, true) == UndrawnReason.None, "rules: otherwise it can be drawn");
        Check(ShownCommandRules.Undrawn(true, 0, double.NaN, true, true) == UndrawnReason.NoRecord, "rules: no instant at all has no record");
    }
}
