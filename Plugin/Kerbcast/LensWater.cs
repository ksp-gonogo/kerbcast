using UnityEngine;

namespace Kerbcast
{
    /*
     * The sea as seen from this camera's eye. Stock decides once a frame
     * whether the main camera is under the sea and tells every shader at
     * once (WaterFog), so without this a camera under the sea draws as dry
     * while the player's view is above it, and one above it draws fogged
     * while the player's is under it. Apply sets stock's two water globals
     * for this eye around the local layers, as UnderwaterFog would set them
     * for a main camera there, and Sky sets the sky shell's depth around the
     * scaled layer; Restore and RestoreSky put back what stock had.
     *
     * Stock changes nothing else for the sea at render time: UnderwaterFog's
     * dimming of the Sun and the sky in OnPreRender is undone in
     * OnPostRender before anything reads it, and it never touches Unity's
     * fog.
     */
    internal sealed class LensWater
    {
        private const string Tag = "[Kerbcast][PICTURE]";
        private static readonly int PosId = Shader.PropertyToID("_LocalCameraPos");
        private static readonly int DirId = Shader.PropertyToID("_LocalCameraDir");
        private static readonly int SkyDepthId = Shader.PropertyToID("_fCamHeightUnderwater");
        /* What UnderwaterFog sets for a camera above the sea. */
        private static readonly Vector4 Dry = new Vector4(1f, 1f, 1f, 0f);

        private readonly MaterialPropertyBlock _block = new MaterialPropertyBlock();
        private readonly Held<Renderer, float> _sky;
        private bool _set;
        private Vector4 _stockPos, _stockDir;
        /* 1 under the sea, 0 above it, -1 before the first frame, for the log. */
        private int _logged = -1;

        public LensWater()
        {
            _sky = new Held<Renderer, float>(SetSkyDepth);
        }

        public void Apply(Vector3 eye, string view)
        {
            _set = false;
            var body = FlightGlobals.currentMainBody;
            if (!HighLogic.LoadedSceneIsFlight || body == null) return;
            double altitude = FlightGlobals.getAltitudeAtPos((Vector3d)eye, body);
            bool under = WaterFog.Under(body.ocean, altitude);
            Vector4 pos = Dry, dir = Dry;
            if (under)
            {
                var up = (Vector3)FlightGlobals.getUpAxis(body, eye);
                pos = new Vector4(eye.x, eye.y, eye.z, (float)altitude);
                dir = new Vector4(up.x, up.y, up.z, 1f);
            }
            Note(under, view, body, altitude);
            var stockPos = Shader.GetGlobalVector(PosId);
            var stockDir = Shader.GetGlobalVector(DirId);
            if (stockPos == pos && stockDir == dir) return;
            _stockPos = stockPos;
            _stockDir = stockDir;
            Shader.SetGlobalVector(PosId, pos);
            Shader.SetGlobalVector(DirId, dir);
            _set = true;
        }

        public void Restore()
        {
            if (!_set) return;
            _set = false;
            Shader.SetGlobalVector(PosId, _stockPos);
            Shader.SetGlobalVector(DirId, _stockDir);
        }

        /* AtmosphereFromGround's sum for the sky shell's depth, from this eye rather than the main camera. */
        public void Sky(Vector3 eye)
        {
            var body = FlightGlobals.currentMainBody;
            var afg = HighLogic.LoadedSceneIsFlight && body != null ? body.afg : null;
            var shell = afg != null ? afg.GetComponent<Renderer>() : null;
            if (shell == null) return;
            double depth = CommandCameraMath.LensDepthM(((Vector3d)eye - body.position).magnitude, afg.pRadius, ScaledSpace.ScaleFactor);
            shell.GetPropertyBlock(_block);
            _sky.Hold(shell, _block.GetFloat(SkyDepthId), WaterFog.SkyDepth(depth, afg.oceanDepthRecip));
        }

        public void RestoreSky() => _sky.Restore();

        private void SetSkyDepth(Renderer shell, float depth)
        {
            if (shell == null) return;
            shell.GetPropertyBlock(_block);
            _block.SetFloat(SkyDepthId, depth);
            shell.SetPropertyBlock(_block);
        }

        /* Logs the eye going under the sea or coming out of it. */
        private void Note(bool under, string view, CelestialBody body, double altitude)
        {
            int state = under ? 1 : 0;
            if (state == _logged) return;
            _logged = state;
            Debug.Log($"{Tag} view={view} event=lens-water state={(under ? "under" : "dry")} body={body.bodyName} altitudeM={altitude:F1}");
        }
    }
}
