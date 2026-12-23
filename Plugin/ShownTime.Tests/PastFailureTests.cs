using System;
using System.IO;
using System.Runtime.CompilerServices;
using Kerbcast;
using Kerbcast.Api;

/* What a recorded instant that went wrong is sent as, and how often its error is logged. */
static partial class Program
{
    static void PastFailureTests([CallerFilePath] string here = null)
    {
        Check(PastFailures.Undrawn(UndrawnReason.None, true) == UndrawnReason.None, "past failure: a drawn and published instant sends nothing more");
        Check(PastFailures.Undrawn(UndrawnReason.None, false) == UndrawnReason.Unknown, "past failure: a draw that published nothing goes out black as Unknown");
        Check(PastFailures.Undrawn(UndrawnReason.NoRecord, false) == UndrawnReason.NoRecord, "past failure: an instant that could not be placed keeps its own reason");
        Check(PastFailures.Undrawn(UndrawnReason.Unknown, false) == UndrawnReason.Unknown, "past failure: as does one whose placing threw");

        var f = new PastFailures();
        Check(f.Due(100, out int unlogged) && unlogged == 0, "past failure: the first error is logged");
        int logged = 0;
        for (int i = 1; i < 300; i++)
            if (f.Due(100 + i / 30.0, out _)) logged++;
        Check(logged == 0, "past failure: an error every frame is not logged again within the window");
        Check(f.Due(100 + PastFailures.LogEveryS, out unlogged) && unlogged == 299, "past failure: the next after the window is, with the count left out");
        Check(!f.Due(100 + PastFailures.LogEveryS + 1, out _) && f.Due(100 + 2 * PastFailures.LogEveryS, out unlogged) && unlogged == 1,
            "past failure: and the count starts again");

        string camera = File.ReadAllText(Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast", "KerbcastCamera.cs"));
        string draw = Between(camera, "case ShownStep.Draw:", "return;");
        int end = draw.IndexOf("finally { EndPast(); }", StringComparison.Ordinal);
        int judged = draw.IndexOf("undrawn = PastFailures.Undrawn(undrawn, published);", StringComparison.Ordinal);
        int sent = draw.IndexOf("PublishUndrawn(shown, undrawn)", StringComparison.Ordinal);
        Check(draw.Contains("published = RenderFrame(shown)") && end > 0 && judged > end && sent > judged,
            "past failure: a draw that sent nothing is ended, then sent black with a reason");
        string frame = Between(camera, "private bool RenderFrame(", "\n        }\n");
        Check(frame.Contains("return published;") && !frame.Contains("LogRateLimited("),
            "past failure: the render says whether it sent a frame, and logs a recorded instant's errors at their own pace");
    }
}
