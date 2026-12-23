using UnityEngine;

namespace Kerbcast
{
    /* Ground under the cameras that show a recorded instant (PastGrounds). */
    public sealed partial class KerbcastCore
    {
        private readonly PastGrounds _pastGrounds = new PastGrounds();
        private PastSites _pastSites;

        /* The buildings drawn on that ground (PastSites); null until a camera first needs ground. */
        internal PastSites PastSites => _pastSites;
        /* Real seconds with the game running: a pause, such as the flight results after a crash, gives up no ground nobody could watch meanwhile. */
        private float _groundClock;

        private void TendGround()
        {
            if (Planetarium.fetch == null) return;
            if (Time.timeScale > 0f) _groundClock += Time.unscaledDeltaTime;
            _pastGrounds.Tend(_cameras, CommandAuthority.ShownTimes, Planetarium.GetUniversalTime(), CaptureEpoch.Game.Value,
                Time.frameCount, _groundClock);
            if (_pastSites == null)
            {
                if (_pastGrounds.Count == 0) return;
                _pastSites = new PastSites();
            }
            for (int i = 0; i < _pastGrounds.Count; i++) _pastSites.Want(_pastGrounds.BodyAt(i), _groundClock);
            _pastSites.Tend(_groundClock);
        }

        private void DropSites()
        {
            _pastSites?.Dispose();
            _pastSites = null;
        }
    }
}
