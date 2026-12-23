using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* One transform of a part, relative to its parent, as plain numbers. */
    internal struct ChainNode
    {
        public string Name;
        /* Index of the parent node, -1 for the part itself. */
        public int Parent;
        public DVec3 Position;
        public DQuat Rotation;
        public DVec3 Scale;
    }

    /* Reads a transform hierarchy, so the walk can run on something other than Unity's. */
    internal interface IChainReader<T>
    {
        bool TryParent(T node, out T parent);
        ChainNode Read(T node);
    }

    /*
     * The transforms of a part that place its camera and its pan joints: the
     * part itself and everything between it and each of them, as they stood
     * when taken. Enough to rebuild the same hierarchy once the part is gone,
     * and to place a point of it with no hierarchy at all. The first node is
     * the part, at its own origin and unturned, carrying its scale; a parent
     * always comes before its children.
     */
    internal sealed class MountChain
    {
        private const int MaxDepth = 256;

        private readonly ChainNode[] _nodes;
        private readonly Dictionary<string, int> _targets;

        private MountChain(ChainNode[] nodes, Dictionary<string, int> targets)
        {
            _nodes = nodes;
            _targets = targets;
        }

        public IReadOnlyList<ChainNode> Nodes => _nodes;

        /* Each transform asked for by name, with the node it was found at. */
        public IEnumerable<KeyValuePair<string, int>> Targets => _targets;

        /* A chain as Nodes and Targets gave it, or null for one Of could not have made. */
        public static MountChain From(IReadOnlyList<ChainNode> nodes, IEnumerable<KeyValuePair<string, int>> targets)
        {
            if (nodes == null || nodes.Count == 0 || nodes[0].Parent != -1) return null;
            for (int i = 1; i < nodes.Count; i++)
                if (nodes[i].Parent < 0 || nodes[i].Parent >= i) return null;
            var found = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in targets)
            {
                if (string.IsNullOrEmpty(t.Key) || t.Value < 0 || t.Value >= nodes.Count || found.ContainsKey(t.Key)) return null;
                found[t.Key] = t.Value;
            }
            var copy = new ChainNode[nodes.Count];
            for (int i = 0; i < copy.Length; i++) copy[i] = nodes[i];
            return new MountChain(copy, found);
        }

        /* The node a transform asked for by name was found at. False for a name the part does not have. */
        public bool TryFind(string name, out int node)
        {
            node = -1;
            return !string.IsNullOrEmpty(name) && _targets.TryGetValue(name, out node);
        }

        /* A target that is null, or not below the part, is left out, as a name the part does not have. */
        public static MountChain Of<T, TReader>(T part, IEnumerable<KeyValuePair<string, T>> targets, TReader reader)
            where T : class where TReader : IChainReader<T>
        {
            var root = reader.Read(part);
            root.Parent = -1;
            root.Position = default;
            root.Rotation = DQuat.Identity;
            var nodes = new List<ChainNode> { root };
            var index = new Dictionary<T, int> { [part] = 0 };
            var found = new Dictionary<string, int>(StringComparer.Ordinal);
            var path = new List<T>();
            foreach (var target in targets)
            {
                if (string.IsNullOrEmpty(target.Key) || target.Value == null || found.ContainsKey(target.Key)) continue;
                path.Clear();
                var at = target.Value;
                bool below = true;
                while (!index.ContainsKey(at))
                {
                    path.Add(at);
                    if (path.Count > MaxDepth || !reader.TryParent(at, out at)) { below = false; break; }
                }
                if (!below) continue;
                int parent = index[at];
                for (int i = path.Count - 1; i >= 0; i--)
                {
                    var n = reader.Read(path[i]);
                    n.Parent = parent;
                    parent = nodes.Count;
                    index[path[i]] = parent;
                    nodes.Add(n);
                }
                found[target.Key] = parent;
            }
            return new MountChain(nodes.ToArray(), found);
        }

        /* A point in a node's own axes, in the part's: metres from its origin, along its axes. */
        public DVec3 PointInPart(int node, DVec3 local)
        {
            for (; node >= 0; node = _nodes[node].Parent)
            {
                var n = _nodes[node];
                local = n.Position + n.Rotation.Rotate(Scaled(local, n.Scale));
            }
            return local;
        }

        /* Turned but not scaled, as Unity's TransformDirection has it. */
        public DVec3 DirectionInPart(int node, DVec3 local)
        {
            for (; node >= 0; node = _nodes[node].Parent) local = _nodes[node].Rotation.Rotate(local);
            return local;
        }

        private static DVec3 Scaled(DVec3 v, DVec3 s) => new DVec3(v.X * s.X, v.Y * s.Y, v.Z * s.Z);
    }
}
