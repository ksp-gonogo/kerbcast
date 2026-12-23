using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * How each pan joint stood before anything turned it, and how far it is
     * turned now, for as long as the joint exists. A camera is taken down and
     * built again on the same part when the player switches craft, with the
     * head left where it was, so only the first camera on a joint can read
     * its rest pose off the joint itself.
     */
    internal sealed class JointRests<TJoint, TPose> where TJoint : class
    {
        internal sealed class Joint
        {
            public TPose Pose;
            public float Yaw, Pitch;
        }

        private readonly Dictionary<TJoint, Joint> _joints = new Dictionary<TJoint, Joint>();
        private readonly List<TJoint> _gone = new List<TJoint>();
        private readonly Func<TJoint, bool> _exists;

        public JointRests(Func<TJoint, bool> exists)
        {
            _exists = exists;
        }

        public int Count => _joints.Count;

        /* What is known of `joint`, which stands at `now`: its rest pose when it was never seen before. */
        public Joint Of(TJoint joint, TPose now)
        {
            if (_joints.TryGetValue(joint, out var known)) return known;
            _gone.Clear();
            foreach (var j in _joints.Keys)
                if (!_exists(j)) _gone.Add(j);
            foreach (var j in _gone) _joints.Remove(j);
            _gone.Clear();
            return _joints[joint] = new Joint { Pose = now };
        }
    }
}
