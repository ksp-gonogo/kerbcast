namespace Kerbcast
{
    /*
     * Whether a ModuleJettison's shroud is on its part, as one recorded
     * number. The game shows it while it is not jettisoned (the editor's
     * hide switch counts as jettisoned) and something is attached at its
     * bottom node, unless the module ignores nodes (ModuleJettison
     * SetupJettisonState and CheckAttachNode).
     */
    internal static class ShroudLook
    {
        public const float Hidden = 0f;
        public const float Shown = 1f;

        public static bool IsShown(bool jettisoned, bool hideOverride, bool ignoreNodes, bool bottomAttached) =>
            !jettisoned && !hideOverride && (ignoreNodes || bottomAttached);

        public static float Of(bool jettisoned, bool hideOverride, bool ignoreNodes, bool bottomAttached) =>
            IsShown(jettisoned, hideOverride, ignoreNodes, bottomAttached) ? Shown : Hidden;

        public static bool IsShown(float look) => look >= 0.5f;
    }
}
