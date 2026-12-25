namespace Kerbcast
{
    /*
     * Whether a ModuleStructuralNode's mesh, such as a fairing base's truss
     * or caps, is on its part, as one recorded number. Outside the editor the
     * game shows it while the module is visible and, for one spawned by hand,
     * while it is spawned, else while anything is attached at one of its
     * nodes; reversed for a module that hides when attached
     * (ModuleStructuralNode.CheckDisplay).
     */
    internal static class StructureLook
    {
        public const float Hidden = 0f;
        public const float Shown = 1f;

        public static bool IsShown(bool visible, bool spawnedByHand, bool spawned, bool anyAttached, bool reversed)
        {
            bool shown = visible && (spawnedByHand ? spawned : anyAttached);
            return reversed ? !shown : shown;
        }

        public static float Of(bool shown) => shown ? Shown : Hidden;

        public static bool IsShown(float look) => look >= 0.5f;
    }
}
