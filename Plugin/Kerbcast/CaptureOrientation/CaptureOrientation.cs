/* The capture path's final orientation correction, factored out of
   CaptureCore so the headless orientation proof in ci/kerbcast-shaders
   compiles the SAME source file via the Assets/Editor symlink pattern
   (like Fx/Core and HullcamBlit). CaptureCore itself cannot be symlinked:
   it pulls in the AsyncGPUReadback shim, which the CI Unity project does
   not have.

   HullcamFilterBlit keeps its own pass upright within Unity; this is the one
   step that turns Unity's row order into the sidecar's, for every camera. */

using UnityEngine;

namespace Kerbcast
{
    internal static class CaptureOrientation
    {
        /// <summary>
        /// Flip the frame vertically, in place, just before it is read back.
        /// Unity's readback returns the bottom row first, on D3D11 as on OpenGL,
        /// and the sidecar takes the first row as the top of the picture.
        /// </summary>
        internal static void ApplyReadbackFlip(RenderTexture rt)
        {
            if (rt == null) return;
            var tmp = RenderTexture.GetTemporary(rt.descriptor);
            Graphics.Blit(rt, tmp, new Vector2(1f, -1f), new Vector2(0f, 1f));
            Graphics.Blit(tmp, rt);
            RenderTexture.ReleaseTemporary(tmp);
        }
    }
}
