using System;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

/* ---- nothing is kept before the window opens ---- */
{
    var c = new FirstPictureCost();
    c.Add(CostPart.Ground, 50);
    Check(!c.EndFrame(300) && !c.Open, "a frame with nothing asked of a picture is not reported");
    c.Published(7);
    Check(c.PublishedAt < 0, "nor is a picture sent before the window opens");
}

/* ---- the costliest frame of the window, with its parts ---- */
{
    var c = new FirstPictureCost();
    c.Add(CostPart.Ground, 40);
    c.Begin(0);
    Check(!c.EndFrame(60), "the ground start opens the window, this frame included");
    for (int i = 0; i < 5; i++)
    {
        c.Add(CostPart.Ground, 2);
        c.Begin(1234);
        c.Add(CostPart.Place, 0.5);
        Check(!c.EndFrame(17), $"frame {i + 1} waits for the picture");
    }
    c.Add(CostPart.Place, 1);
    c.Add(CostPart.Prepare, 46);
    c.Add(CostPart.StandInBuild, 12);
    c.Add(CostPart.Render, 30);
    c.Add(CostPart.Warm, 2);
    c.Published(1234);
    Check(!c.EndFrame(180), "the picture's frame");
    Check(!c.EndFrame(20) && !c.EndFrame(18), "the window stays open a few frames after it");
    c.Add(CostPart.Render, 999);
    Check(c.EndFrame(16) && c.Done, "and closes once those are over");
    Check(c.WorstAt == 6 && c.WorstMs == 180, $"the costliest frame is the picture's (frame {c.WorstAt}, {c.WorstMs} ms)");
    Check(c.WorstPart(CostPart.Prepare) == 46 && c.WorstPart(CostPart.Render) == 30 && c.WorstPart(CostPart.Ground) == 0,
        "with that frame's parts alone");
    Check(c.PublishedAt == 6 && c.Camera == 1234, "the camera that asked first and the frame its picture went out");
    string line = c.Line("warm=done");
    Console.WriteLine("     " + line);
    Check(line.StartsWith("[Kerbcast][PICTURE] event=first-picture-cost cam=1234 frames=10 publishedAt=6 worstAt=6 totalMs=180.0 kerbcastMs=79.0 otherMs=101.0 "),
        "one line, its sum leaving out the stand-in builds already counted in preparing the frame");
    Check(line.Contains(" prepareMs=46.0 ") && line.Contains(" standInBuildMs=12.0 ") && line.Contains(" groundDrawMs=0.0 "), "each part by name");
    Check(line.Contains(" firstFrameMs=60.0 firstKerbcastMs=40.0 ") && line.Contains(" medianFrameMs=17.0 ") && line.EndsWith(" warm=done"),
        "with the first frame, an ordinary frame, and what the caller adds");
    c.Add(CostPart.Render, 5);
    c.Begin(9);
    c.Published(9);
    Check(!c.EndFrame(500) && c.WorstMs == 180, "once reported, nothing more is kept");
}

/* ---- a picture that never comes ---- */
{
    var c = new FirstPictureCost();
    c.Begin(5);
    bool closed = false;
    int frames = 0;
    while (!closed && frames < 10 * FirstPictureCost.MaxFrames) { closed = c.EndFrame(16); frames++; }
    Check(closed && frames == FirstPictureCost.MaxFrames && c.PublishedAt < 0, "the window closes after MaxFrames without a picture");
    Check(c.Line().Contains(" publishedAt=none "), "and says none went out");
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"FAILS: {failures}");
return failures == 0 ? 0 : 1;
