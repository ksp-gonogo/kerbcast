using System.Globalization;

namespace Kerbcast
{
    /* What the status file says of a camera whose part is gone. */
    internal static class PartEndStatus
    {
        /* The fields, each on its line and with its comma, or nothing while the part exists. */
        public static string Json(double partEndUt, bool destroyed) =>
            double.IsNaN(partEndUt) ? ""
            : $"      \"partEndUt\": {partEndUt.ToString("R", CultureInfo.InvariantCulture)},\n      \"partDestroyed\": {(destroyed ? "true" : "false")},\n";
    }
}
