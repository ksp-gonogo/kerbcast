namespace Kerbcast
{
    /* What a kept camera does with the capture ShownTimes gave it. Unity-free. */
    internal static class KeptFrames
    {
        /*
         * The picture for `shown`, which is never a held one. A camera given
         * no instant is black now rather than showing the present, so its
         * frame counts as a withheld one: the first instant it is given later
         * is then not behind anything drawn.
         */
        public static KeptPicture Of(ref ShownFrame shown, double partEndUt)
        {
            bool given = shown.Step == ShownStep.Draw;
            var picture = KeptCameras.PictureOf(given ? shown.Ut : (double?)null, shown.Step == ShownStep.Withhold, partEndUt);
            if (!given) shown.Step = ShownStep.Withhold;
            return picture;
        }
    }
}
