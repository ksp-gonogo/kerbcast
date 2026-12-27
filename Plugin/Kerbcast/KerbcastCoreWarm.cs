using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Debug = UnityEngine.Debug;

namespace Kerbcast
{
    /*
     * The one-off work of a camera's first picture of an earlier moment,
     * done ahead of it a slice a frame once a light speed is set, which no
     * such picture can be drawn without. This plugin's code is compiled
     * (CodeWarmup), the picture's own types first, and the scene's spare
     * layers are kept looked up outside any picture. Also where that first
     * picture's cost is reported (FirstPictureCost).
     */
    public sealed partial class KerbcastCore
    {
        private const double WarmMs = 2.0;

        /* The types a picture of an earlier moment runs, compiled first. */
        private static readonly string[] PictureTypes =
        {
            "KerbcastCamera", "PicturePass", "PictureLens", "PastPicture", "CraftStandIns", "PointBatch", "StandIns", "StandInCost",
            "CullView", "PictureCull", "DrawnSpheres", "CraftHider", "PictureBoundary", "Lingering", "RigDrawn", "PartOwners",
            "PastInstant", "BodyReadPool", "RingBodies", "InstantHold", "LensSights", "LensSightsTable", "IdentityReplay", "PastLens",
            "PastLayers", "PastHaze", "PastLight", "PastPlumes", "PlumeSheet", "SmokeSheet", "PlumeLook", "PlumeShape", "PlumeSources",
            "SmokeTrail", "PastLamps", "PartStates", "PartPose", "PartStateHistory", "FairingLook", "ShroudLook", "ChuteLook",
            "StructureLook", "ClampLook", "LightLook", "PanelTurn", "JointRests", "CommandCameraTargetModel", "PastGround",
            "PastGroundMath", "PastGroundGrid", "PastGroundUv", "PastGroundMesh", "PastGroundTiles", "PastGroundHeightCache",
            "PastGroundPath", "PastGroundBudget", "PastGrounds", "PastSites", "PastSiteCull", "SystemLights", "BodyLight",
            "LensFog", "LensWater", "AerialFog", "WaterFog", "GalaxyForLens", "GalaxySky", "ShownTimes",
            "PastFailures", "PastAir", "PastGlareRules", "KeplerBodyTree", "BodyUpdateOrder", "ScaledSunForLens", "SunFlareForLens",
            "ScaledGroundDaylight", "LiveLightTime", "LightHistory", "HistoryTrack", "LightHistoryMath", "DrawnSubject", "AnchorProjector",
        };

        private static CodeWarmup s_warmup;
        private static bool s_warmStopped;
        private static readonly int[] s_warmSpares = new int[32];

        /* What the first picture of an earlier moment in this scene cost. */
        internal FirstPictureCost PictureCost { get; } = new FirstPictureCost();

        /* Once a frame, first thing: closes the last frame's costs and logs them once the window is over. */
        private void EndPictureCostFrame()
        {
            if (!PictureCost.EndFrame(UnityEngine.Time.unscaledDeltaTime * 1000.0)) return;
            string warm = s_warmup == null ? "warm=off" : s_warmup.Done ? "warm=done" : $"warm=running warmed={s_warmup.Compiled}";
            Debug.Log(PictureCost.Line(warm));
        }

        /* Once a frame, outside any render. */
        private void TendWarmup()
        {
            if (s_warmStopped || !LightTime.LightSpeed.HasValue) return;
            long t0 = Stopwatch.GetTimestamp();
            try
            {
                /* Looked up again every so often, which is better done here than inside a picture. */
                SystemLights.Spares(s_warmSpares);
                if (s_warmup == null) s_warmup = new CodeWarmup(WarmOrder(), FillTree, () => s_frameClock.Elapsed.TotalMilliseconds);
                if (s_warmup.Done || !s_warmup.Step(WarmMs)) return;
                Debug.Log($"[Kerbcast][PICTURE] event=code-warmed methods={s_warmup.Compiled} failed={s_warmup.Failed} "
                    + $"workMs={s_warmup.WorkMs.ToString("F0", CultureInfo.InvariantCulture)} frames={s_warmup.Steps}"
                    + (s_warmup.FirstFailure != null ? $" firstFailure=\"{s_warmup.FirstFailure}\"" : ""));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Kerbcast][PICTURE] event=code-warm stopped: {ex.GetType().Name}: {ex.Message}");
                s_warmStopped = true;
            }
            finally
            {
                PictureCost.Add(CostPart.Warm, (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
            }
        }

        private static readonly Type[] s_trees = { typeof(KeplerBodyTree), typeof(RingBodies<KeplerBodyTree>) };

        /* The body trees the solves are run with, for their generic code. */
        private static Type[] FillTree(Type parameter) =>
            Array.IndexOf(parameter.GetGenericParameterConstraints(), typeof(IBodyTree)) >= 0 ? s_trees : null;

        /* This plugin's types, those a picture of an earlier moment runs first, each with the types nested in it. */
        private static List<Type> WarmOrder()
        {
            Type[] all;
            try { all = typeof(KerbcastCore).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { all = ex.Types; }
            var first = new HashSet<string>(PictureTypes);
            var picture = new List<Type>();
            var rest = new List<Type>();
            foreach (var t in all)
            {
                if (t == null) continue;
                var top = t;
                while (top.DeclaringType != null) top = top.DeclaringType;
                (first.Contains(top.Name) ? picture : rest).Add(t);
            }
            picture.AddRange(rest);
            return picture;
        }
    }
}
