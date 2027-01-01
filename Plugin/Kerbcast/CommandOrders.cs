using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* A command camera's aim as it was ordered; a null Aim is its default craft. */
    internal sealed class AimOrder
    {
        public readonly CommandAim Aim;
        /* Built for an Orbit aim, null for any other. */
        public readonly Orbit Orbit;

        public AimOrder(CommandAim aim, Orbit orbit)
        {
            Aim = aim;
            Orbit = orbit;
        }
    }

    /* A camera network's members and holds as they were ordered. */
    internal sealed class NetworkOrder
    {
        public readonly List<NetworkVantageSpec> Specs;
        /* Each vantage exactly as asked, heights and bearings included, to tell a re-sent vantage from a moved one. */
        public readonly string[] Asked;
        public readonly NetworkTuning Tuning;

        public NetworkOrder(IList<NetworkVantageSpec> specs, NetworkTuning tuning)
        {
            int n = Math.Min(specs.Count, NetworkMath.MaxVantages);
            Specs = new List<NetworkVantageSpec>(n);
            Asked = new string[n];
            for (int i = 0; i < n; i++)
            {
                Specs.Add(specs[i]);
                Asked[i] = specs[i].Vantage.ToString();
            }
            Tuning = tuning;
        }

        public static bool Same(NetworkOrder a, NetworkOrder b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a.Specs.Count != b.Specs.Count || !a.Tuning.Equals(b.Tuning)) return false;
            for (int i = 0; i < a.Specs.Count; i++)
                if (a.Asked[i] != b.Asked[i] || a.Specs[i].Label != b.Specs[i].Label || a.Specs[i].Fallback != b.Specs[i].Fallback) return false;
            return true;
        }
    }

    /*
     * Every command camera's aims and every network's member lists, with the
     * game time each was given, for a camera showing an earlier instant.
     * Kept for the process, since the default camera and a saved network wear
     * the same id in every scene; the cameras themselves end with theirs. Not
     * saved with the game: after a restart the first order is the one that
     * stands then.
     */
    internal static class CommandOrders
    {
        public static readonly OrderLogs<AimOrder> Aims =
            new OrderLogs<AimOrder>((a, b) => CommandAim.SameAs(a.Aim, b.Aim), o => o.Aim == null);
        public static readonly OrderLogs<NetworkOrder> Lists = new OrderLogs<NetworkOrder>(NetworkOrder.Same);
        public static readonly CraftMerges Merges = new CraftMerges();

        private static bool s_settled;
        private static string s_game;

        /* NaN until the scene is ready: while a scene wakes the game's clock can still read an earlier one's time. */
        public static double Now => s_settled ? Planetarium.GetUniversalTime() : double.NaN;

        /* A scene of the save `game` starts. Another save's orders go. */
        public static void SceneStarted(string game)
        {
            s_settled = false;
            Aims.Unsettle();
            Lists.Unsettle();
            if (game == s_game) return;
            s_game = game;
            Aims.Clear();
            Lists.Clear();
            Merges.Clear();
        }

        /*
         * Once a frame, before anything reads an order. Until the scene's
         * clock can be trusted nothing is stamped or taken to have run back:
         * a camera at the present follows its last order all the same, and
         * one at an earlier instant reads the orders of the scenes before.
         */
        public static void Settle()
        {
            if (Planetarium.fetch == null) return;
            if (!s_settled && !LightHistoryHost.SceneReady) return;
            s_settled = true;
            double now = Now;
            Aims.Settle(now);
            Lists.Settle(now);
            Merges.Rewind(now);
        }

        /* `floor` is the oldest instant the record can draw. */
        public static void Trim(double floor)
        {
            Aims.Trim(floor);
            Lists.Trim(floor);
        }

        /* Whether the aim and the list camera `flightId` stood under at `ut` are known: always, but for what the logs' cap has dropped. */
        public static bool KnownAt(uint flightId, double ut) => !Aims.CutBefore(flightId, ut) && !Lists.CutBefore(flightId, ut);

        public static void Forget(uint flightId)
        {
            Aims.Forget(flightId);
            Lists.Forget(flightId);
        }
    }
}
