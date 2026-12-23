using System;
using Kerbcast.Api;

namespace Kerbcast
{
    /*
     * ICommand.KeepHistory: how much longer than the picture needs the light
     * history reaches back, and for whom. There is one for the process, so it
     * outlives the scene and the lock; it ends when its owner asks for 0 or
     * loses its reservation, another owner takes the lock, or a different
     * game loads. Unity-free.
     */
    internal sealed class HistoryKeep
    {
        private readonly Action<double> _apply;
        private readonly Action _accepted;

        /* `apply` is handed the seconds on every change, and `accepted` is called on every Keep that returns true. */
        public HistoryKeep(Action<double> apply, Action accepted = null)
        {
            _apply = apply;
            _accepted = accepted;
        }

        public double Seconds { get; private set; }
        /* Null while Seconds is 0. */
        public string Owner { get; private set; }

        /* `commandLock` is null when Kerbcast is not running here; ending needs only to be the owner. */
        public bool Keep(CommandLock commandLock, double seconds, string owner, float realNow)
        {
            bool holds = commandLock != null && commandLock.Holds(owner);
            if (holds) commandLock.Heartbeat(realNow);
            if (!Vec3d.Finite(seconds) || seconds < 0) return false;
            if (!holds && !(seconds == 0 && Owns(owner))) return false;
            Apply(seconds, seconds > 0 ? owner : null);
            _accepted?.Invoke();
            return true;
        }

        public void LockTaken(string owner)
        {
            if (!Owns(owner)) End();
        }

        public void ReservationCleared(string owner)
        {
            if (Owns(owner)) End();
        }

        public void End() => Apply(0, null);

        private bool Owns(string owner) => owner != null && string.Equals(Owner, owner, StringComparison.Ordinal);

        private void Apply(double seconds, string owner)
        {
            Owner = owner;
            if (seconds == Seconds) return;
            Seconds = seconds;
            _apply(seconds);
        }
    }
}
