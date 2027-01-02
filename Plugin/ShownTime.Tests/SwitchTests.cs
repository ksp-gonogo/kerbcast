using System;
using System.IO;
using System.Runtime.CompilerServices;
using Kerbcast;
using Kerbcast.Api;

/* What a camera carries across an order, a switch of craft and a frame that failed. */
static partial class Program
{
    sealed class Joint
    {
        public bool Gone;
        public float Angle;
    }

    static void RefusesPresentTests()
    {
        var times = new ShownTimes(() => 0);
        var held = NewLock();
        held.Take("m", LockOptions.None, null, 0f);
        var ago = new ShownTime { AtUt = 1000, ShownUt = 400, Rate = 1, NotAfterUt = double.PositiveInfinity };
        ShownTimeResult Show(uint id, ShownTime shown) => times.Set(held, id, ShownCamera.Part, true, shown, "m", 0f);
        Check(!times.RefusesPresent(1, 1000, false), "in flight: a camera nobody ordered keeps the frames it has on the way");
        Check(times.RefusesPresent(1, 1000, true), "in flight: until nothing unordered may be shown");
        Show(1, ago);
        Check(times.RefusesPresent(1, 1000, false) && times.RefusesPresent(1, 1000, true), "in flight: once told to show an earlier instant it drops a frame of the present");
        Check(!times.RefusesPresent(2, 1000, false), "in flight: which changes nothing for another camera");
        Show(1, null);
        Check(!times.RefusesPresent(1, 1000, true), "in flight: told to show the present it keeps them");
        Show(1, new ShownTime { AtUt = 1000, ShownUt = 1000, Rate = 1, NotAfterUt = double.PositiveInfinity });
        Check(!times.RefusesPresent(1, 1000, false), "in flight: as it does on a clock that reads the present");
        Show(1, ago);
        times.Clear();
        Check(!times.RefusesPresent(1, 1000, false), "in flight: and once the lock is let go");
    }

    static void JointRestTests()
    {
        var rests = new JointRests<Joint, float>(j => !j.Gone);
        var joint = new Joint { Angle = 7 };
        var first = rests.Of(joint, joint.Angle);
        first.Yaw = 30;
        joint.Angle = 37;
        var again = rests.Of(joint, joint.Angle);
        Check(again.Pose == 7 && again.Yaw == 30, "joint: a camera built again on a turned head knows its rest and how far it is turned");
        var other = new Joint { Angle = 90 };
        Check(rests.Of(other, other.Angle).Pose == 90 && rests.Of(other, 0).Yaw == 0, "joint: each head has its own");
        joint.Gone = true;
        rests.Of(new Joint(), 0);
        Check(rests.Count == 2, "joint: one whose part is gone is forgotten");
    }

    static void SwitchSourceTests([CallerFilePath] string here = null)
    {
        string dir = Path.Combine(Path.GetDirectoryName(here), "..", "Kerbcast");
        string camera = File.ReadAllText(Path.Combine(dir, "KerbcastCamera.cs")), capture = File.ReadAllText(Path.Combine(dir, "CaptureCore.cs"));
        string frame = Between(camera, "private bool RenderFrame(", "\n        }\n");
        int clear = frame.IndexOf("if (past || _galaxyCam == null || (_layers & CameraLayers.Galaxy) == 0) ClearCapture();", StringComparison.Ordinal);
        Check(clear > 0 && clear < frame.IndexOf("CameraLayers.Galaxy", StringComparison.Ordinal), "past frame: the picture is wiped before the first layer, whichever layers are on");
        string drain = Between(capture, "internal void Drain()", "\n        }\n");
        int drop = drain.IndexOf("_inFlight.ShowsPresent(slot) && _presentRefused", StringComparison.Ordinal);
        Check(drop > 0 && drop < drain.IndexOf("ProcessReadback(slot)", StringComparison.Ordinal), "in flight: a refused frame never reaches the ring");
        Check(frame.Contains("meta.ShowsPresent = !past && Rig == null"), "in flight: only a part camera's present frame can be refused");
        string mount = File.ReadAllText(Path.Combine(dir, "HullcamMountSource.cs"));
        string built = Between(camera, "_capture.BuildTargets(renderWidth, renderHeight);", "ApplyLayers();");
        Check(built.Contains("_pan?.ToRest();") && built.Contains("_pan?.Steer(_panYawCurrent, _panPitchCurrent);") && mount.Contains("_pan?.ToRest();"),
            "joint: the lens is measured on the head at rest, and the head is turned back");
    }
}
