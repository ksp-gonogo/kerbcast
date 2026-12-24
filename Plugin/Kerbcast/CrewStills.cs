using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Kerbcast
{
    /*
     * Still portraits of kerbals, for a kerbal camera told to show an instant
     * its kerbal sat in a seat. Each shows the kerbal alone against a plain
     * dark background: no cabin, props or other crew, any of which could show
     * the moment it was taken rather than the instant it stands for. They
     * live for the game session and are not saved. Main thread only.
     */
    internal static class CrewStills
    {
        public const int Side = 256;
        public const int Full = -2;
        /* A neutral dark slate, as a portrait card's backdrop. */
        private static readonly Color Backdrop = new Color(0.13f, 0.14f, 0.16f, 1f);

        private static readonly FieldInfo s_willRenderCanvases =
            typeof(Canvas).GetField("willRenderCanvases", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly List<Renderer> s_hidden = new List<Renderer>();
        private static readonly List<Renderer> s_scratch = new List<Renderer>();
        private static StillShelf<RenderTexture> s_shelf;
        private static string s_game;
        private static bool s_hooked;
        private static bool s_toldFull;

        private static StillShelf<RenderTexture> Shelf
        {
            get
            {
                if (s_shelf == null) s_shelf = new StillShelf<RenderTexture>(Release);
                if (!s_hooked)
                {
                    s_hooked = true;
                    LightHistoryHost.History.Rewound += ut => s_shelf.Rewind(ut);
                }
                string game = LightHistoryHost.CurrentGameIdentity();
                if (game != s_game)
                {
                    s_shelf.Clear();
                    s_game = game;
                }
                return s_shelf;
            }
        }

        private static void Release(RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            UnityEngine.Object.Destroy(rt);
        }

        /* What a portrait shows of a kerbal that can change between portraits. */
        public static string Look(ProtoCrewMember pcm) =>
            pcm == null ? "" : $"{(int)pcm.suit}|{pcm.ComboId}|{(pcm.hasHelmetOn ? 1 : 0)}|{(pcm.hasNeckRingOn ? 1 : 0)}";

        public static bool Wants(string kerbal, string look) => Shelf.Wants(kerbal, look);

        /* The portrait for instant `ut` (StillShelf.Pick), skipping any whose texture lost its contents. */
        public static RenderTexture Pick(string kerbal, double ut)
        {
            var shelf = Shelf;
            for (int guard = 0; guard < StillShelf<RenderTexture>.PerKerbal + 1; guard++)
            {
                var rt = shelf.Pick(kerbal, ut);
                if (rt == null || rt.IsCreated()) return rt;
                shelf.Forget(kerbal, rt);
            }
            return null;
        }

        /* Drops what no instant the history can still answer for would show. */
        public static void Trim(double floorUt) => s_shelf?.Trim(floorUt);

        /*
         * Renders kerbal `k`, seated, through `cam` into a new portrait taken
         * at `ut`, with nothing else in frame: the camera sees only the layers
         * the kerbal's own renderers are on, and every other renderer on
         * those layers in the craft's cabins is switched off for the render.
         * Everything is put back as it was. Returns how many renderers were
         * hidden, -1 when no portrait was taken, or Full when it was taken but
         * the shelf had no room for it.
         */
        public static int Take(string kerbal, string look, Kerbal k, Camera cam, Vessel vessel, double ut, out int layers)
        {
            layers = 0;
            if (k == null || cam == null || string.IsNullOrEmpty(kerbal)) return -1;
            s_scratch.Clear();
            k.GetComponentsInChildren(false, s_scratch);
            var subject = k.transform;
            foreach (var r in s_scratch)
                if (r != null && r.enabled) layers |= 1 << r.gameObject.layer;
            if (layers == 0) return -1;

            var rt = new RenderTexture(Side, Side, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, name = "KerbcastCrewStill" };
            if (!rt.Create())
            {
                UnityEngine.Object.Destroy(rt);
                return -1;
            }

            s_hidden.Clear();
            var heads = k.HeadRenderers;
            bool headsHidden = false;
            if (heads != null)
                foreach (var h in heads) headsHidden |= h != null && !h.enabled;
            var prevTarget = cam.targetTexture;
            var prevClear = cam.clearFlags;
            var prevBack = cam.backgroundColor;
            int prevMask = cam.cullingMask;
            object canvas = null;
            bool swapped = false;
            bool rendered = false;
            try
            {
                HideOthers(vessel, subject, layers);
                /* Looking out through this kerbal's eyes hides its head; the game's own portrait puts it back the same way. */
                if (headsHidden) k.IVADisable(false);
                cam.targetTexture = rt;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = Backdrop;
                cam.cullingMask = layers;
                if (s_willRenderCanvases != null)
                {
                    canvas = s_willRenderCanvases.GetValue(null);
                    s_willRenderCanvases.SetValue(null, null);
                    swapped = true;
                }
                cam.Render();
                rendered = true;
            }
            finally
            {
                if (swapped) s_willRenderCanvases.SetValue(null, canvas);
                cam.targetTexture = prevTarget;
                cam.clearFlags = prevClear;
                cam.backgroundColor = prevBack;
                cam.cullingMask = prevMask;
                if (headsHidden) k.IVAEnable(false);
                foreach (var r in s_hidden)
                    if (r != null) r.enabled = true;
                if (!rendered) Release(rt);
            }
            int hidden = s_hidden.Count;
            s_hidden.Clear();
            if (!Shelf.Put(kerbal, look, ut, rt))
            {
                if (!s_toldFull)
                {
                    s_toldFull = true;
                    Debug.LogWarning($"[Kerbcast] no room for another kerbal's still portrait: {StillShelf<RenderTexture>.Total} kerbals each have only one, so a newly seen kerbal stays without one");
                }
                return Full;
            }
            Shelf.Trim(LightHistoryHost.History.FloorUt);
            return hidden;
        }

        /* Switches off every renderer on `layers` in the craft's cabins and its crew that is not part of `subject`. */
        private static void HideOthers(Vessel vessel, Transform subject, int layers)
        {
            if (vessel == null || vessel.parts == null) return;
            foreach (var p in vessel.parts)
            {
                if (p == null) continue;
                if (p.internalModel != null) HideUnder(p.internalModel.transform, subject, layers);
                foreach (var crew in p.protoModuleCrew)
                {
                    var other = crew?.KerbalRef;
                    if (other != null && other.transform != subject) HideUnder(other.transform, subject, layers);
                }
            }
        }

        private static void HideUnder(Transform root, Transform subject, int layers)
        {
            s_scratch.Clear();
            root.GetComponentsInChildren(false, s_scratch);
            foreach (var r in s_scratch)
            {
                if (r == null || !r.enabled || (layers & (1 << r.gameObject.layer)) == 0 || r.transform.IsChildOf(subject)) continue;
                r.enabled = false;
                s_hidden.Add(r);
            }
        }
    }
}
