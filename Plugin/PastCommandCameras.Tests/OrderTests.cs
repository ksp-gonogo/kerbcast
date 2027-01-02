using System.Collections.Generic;
using Kerbcast;
using Kerbcast.Api;

static partial class Program
{
    static OrderLogs<string> Orders() => new OrderLogs<string>((a, b) => a == b, o => o == "default");

    static string At(OrderLogs<string> logs, double ut, uint id = 7) => logs.TryAt(id, ut, out string o, out _) ? o : null;

    static int Count(OrderLogs<string> logs, uint id = 7)
    {
        var kept = new List<string>();
        logs.Kept(id, kept);
        return kept.Count;
    }

    static void OrderTests()
    {
        var logs = Orders();
        logs.Settle(90);
        Check(At(logs, 90) == null, "orders: a camera never told anything has none");
        logs.Give(7, "default", 95);
        Check(At(logs, 95) == null, "orders: saying the default where nothing was ordered is no order");
        logs.Give(7, "A", 100);
        logs.Give(7, "B", 200);
        logs.Give(7, "default", 300);
        Check(At(logs, 100) == "A" && At(logs, 199.9) == "A" && At(logs, 200) == "B" && At(logs, 299) == "B",
            "orders: an instant reads the order that stood then");
        Check(At(logs, 300) == "default" && At(logs, 1e9) == "default", "orders: a cleared aim is an order like any other");
        Check(At(logs, 50) == "A", "orders: before the first, the first");
        Check(logs.TryAt(7, 250, out _, out double given) && given == 200, "orders: and when it was given");
        Check(At(logs, 200, 8) == null, "orders: each camera has its own");

        string standing = new string("x".ToCharArray());
        logs = Orders();
        logs.Settle(0);
        logs.Give(7, standing, 10);
        string again = new string("x".ToCharArray());
        Check(ReferenceEquals(logs.Give(7, again, 20), standing) && Count(logs) == 1, "orders: the same order again adds nothing and answers the one that stands");
        logs.Give(7, "y", 30);
        logs.Give(7, "z", 30);
        Check(Count(logs) == 2 && At(logs, 30) == "z", "orders: a second at the same game time replaces the first");
        Check(ReferenceEquals(logs.Give(7, again, 30), standing) && Count(logs) == 1, "orders: and one that goes back to what stood before leaves no trace");

        logs = Orders();
        logs.Settle(0);
        logs.Give(7, "A", 100);
        logs.Give(7, "B", 200);
        logs.Give(7, "C", 300);
        logs.Trim(250);
        Check(Count(logs) == 2 && At(logs, 250) == "B", "trim: the order that stood at the floor stays");
        logs.Trim(300);
        Check(Count(logs) == 1 && At(logs, 300) == "C", "trim: until the next one reaches it");
        logs.Trim(1e9);
        logs.Trim(double.NegativeInfinity);
        Check(At(logs, 1e9) == "C", "trim: the last one never goes");

        logs = Orders();
        logs.Settle(0);
        for (int i = 0; i < OrderLogs<string>.MaxEntries + 1; i++) logs.Give(7, i.ToString(), i + 1);
        Check(Count(logs) == OrderLogs<string>.MaxEntries * 3 / 4 + 1 && At(logs, 1e9) == OrderLogs<string>.MaxEntries.ToString()
            && At(logs, 0) == (OrderLogs<string>.MaxEntries / 4).ToString(), "orders: past the cap the oldest go");

        logs = Orders();
        logs.Settle(0);
        logs.Give(7, "A", 100);
        logs.Give(7, "B", 200);
        logs.Unsettle();
        logs.Give(7, "watch", double.NaN);
        Check(At(logs, 1e9) == "B", "scene: an order given before the clock is right waits, and the last scene's history is there");
        logs.Settle(250);
        Check(At(logs, 249) == "B" && At(logs, 250) == "watch" && At(logs, 150) == "A", "scene: it stands from the scene's first frame");
        logs.Unsettle();
        logs.Give(7, "default", double.NaN);
        logs.Settle(150);
        Check(At(logs, 149) == "A" && At(logs, 150) == "default" && At(logs, 1e9) == "default" && Count(logs) == 2,
            "quickload: what came after is forgotten, and the aim standing then counts from that moment");
        logs.Give(7, "C", 160);
        logs.Unsettle();
        logs.Settle(155);
        Check(At(logs, 1e9) == "default", "quickload: a camera not there yet keeps what stood at that time");

        logs = Orders();
        logs.Settle(0);
        logs.Give(7, "A", 100);
        logs.Give(7, "B", 200);
        logs.Settle(150);
        Check(At(logs, 149) == "A" && At(logs, 150) == "B", "time back within a scene: the live order still stands, from then");
        logs.Unsettle();
        logs.Give(7, "late", double.NaN);
        logs.Unsettle();
        logs.Settle(160);
        Check(At(logs, 1e9) == "B", "scene: an order no frame ever took is dropped with its scene");

        var held = Orders();
        held.Settle(0);
        held.Give(7, "A", 100);
        held.Give(7, "B", 200);
        held.Unsettle();
        held.Give(7, "watch", double.NaN, yields: true);
        held.Settle(250);
        Check(At(held, 1e9) == "B" && Count(held) == 2, "resume: after a scene change the last order stands, not the saved watch");
        held.Unsettle();
        held.Give(7, "default", double.NaN, yields: true);
        held.Give(7, "watch", double.NaN, yields: true);
        held.Settle(150);
        Check(At(held, 1e9) == "A" && Count(held) == 1, "resume: after a quickload the order of that time stands");
        Check(held.Give(7, "watch", 160, yields: true) == "A" && Count(held) == 1, "resume: so it does for a camera built once the clock is right");
        held.Unsettle();
        held.Give(7, "watch", double.NaN, yields: true);
        held.Give(7, "C", double.NaN);
        held.Settle(170);
        Check(At(held, 170) == "C" && At(held, 169) == "A", "resume: an aim given meanwhile is an order like any other");
        held.Unsettle();
        held.Give(7, "watch", double.NaN, yields: true);
        held.Settle(50);
        Check(At(held, 50) == "watch" && Count(held) == 1, "resume: back before every order, the saved watch is taken");
        Check(held.Give(8, "watch", 60, yields: true) == "watch" && At(held, 60, 8) == "watch", "resume: and by a camera never told anything");

        logs.Forget(7);
        Check(At(logs, 1e9) == null, "forget: a new camera under the id starts with none");
        logs.Give(7, "A", 170);
        logs.Clear();
        logs.Settle(5);
        logs.Give(7, "B", 6);
        Check(Count(logs) == 1 && At(logs, 1e9) == "B", "another game: nothing carries over");
    }

    static void CutTests()
    {
        int max = OrderLogs<string>.MaxEntries;
        var logs = Orders();
        logs.Settle(0);
        for (int i = 0; i < max; i++) logs.Give(7, i.ToString(), i + 1);
        Check(!logs.CutBefore(7, 0), "cut: nothing is missing while every order fits, even before the first");
        logs.Give(7, "last", max + 1);
        double cut = max / 4 + 1;
        Check(logs.CutBefore(7, cut - 0.5) && logs.CutBefore(7, 0), "cut: an instant whose order the cap dropped is not known");
        Check(!logs.CutBefore(7, cut) && At(logs, cut) == (max / 4).ToString(), "cut: from the oldest order left on, it is");
        Check(!logs.CutBefore(8, 0), "cut: another camera lost nothing");
        logs.Trim(cut + 100);
        Check(logs.CutBefore(7, cut - 0.5) && !logs.CutBefore(7, cut), "cut: a trim to the record's floor moves it nowhere");
        logs.Unsettle();
        logs.Settle(50);
        logs.Give(7, "again", 60);
        Check(logs.CutBefore(7, 49) && !logs.CutBefore(7, 55), "cut: gone back before it, only what is before then is unknown");
        logs.Forget(7);
        logs.Give(7, "new", 70);
        Check(!logs.CutBefore(7, 0), "cut: a new camera under the id has lost nothing");

        logs = Orders();
        logs.Settle(0);
        logs.Give(7, "A", 100);
        logs.Give(7, "B", 200);
        logs.Trim(300);
        Check(!logs.CutBefore(7, 50), "cut: a trim alone is none");
    }

    sealed class Member
    {
        public string Asked;
    }

    static void MemberTests()
    {
        var lists = new MemberLists<string, Member>(m => m.Asked);
        List<Member> Set(string order, List<Member> replaced, params string[] asked) =>
            lists.Replace(order, asked, replaced, i => new Member { Asked = asked[i] });
        List<Member> Stand(string order, List<Member> inForce, List<Member> last, params string[] asked) =>
            lists.Of(order, asked, inForce, last, i => new Member { Asked = asked[i] });

        var ab = Set("1", new List<Member>(), "pad", "KSC");
        var b = Set("2", ab, "KSC");
        Check(b.Count == 1 && ReferenceEquals(b[0], ab[1]), "members: one kept through a change is the same one");
        var ba = Set("3", b, "KSC", "pad");
        Check(ReferenceEquals(ba[0], ab[1]) && !ReferenceEquals(ba[1], ab[0]), "members: one removed and added back starts afresh");
        Check(ReferenceEquals(Stand("1", ba, ba, "pad", "KSC")[0], ab[0]), "members: an earlier list still has its own");
        Check(lists.All.Count == 3, "members: each is counted once");
        var back = Set("1", b, "pad", "KSC");
        Check(!ReferenceEquals(back[0], ab[0]) && ReferenceEquals(back[1], ab[1]), "members: nor is one brought back by setting the same earlier list again");
        var old = Stand("0", ba, back, "KSC", "moon", "pad");
        Check(ReferenceEquals(old[0], ba[0]) && ReferenceEquals(old[2], ba[1]) && old[1] != null, "members: a list from before this scene takes those in force");
        var twice = Set("4", ba, "KSC", "KSC");
        Check(!ReferenceEquals(twice[0], twice[1]), "members: one place listed twice is two");
        lists.Keep(new[] { "4" });
        Check(lists.All.Count == 2, "members: one no list kept names is let go");
    }

    static void MergeTests()
    {
        var m = new CraftMerges();
        m.Note(1, 2, 100);
        m.Note(1, 2, 100);
        m.Note(2, 3, 200);
        Check(m.Follow(1, 50) == 3, "merge: an order from before both docks names the last survivor");
        Check(m.Follow(1, 150) == 1 && m.Follow(2, 150) == 3, "merge: one given after a dock is not taken through it");
        Check(m.Follow(0, 0) == 0 && m.Follow(9, 0) == 9, "merge: a craft that never docked is itself");
        m.Rewind(150);
        Check(m.Follow(1, 50) == 2, "merge: a dock that has not happened again is forgotten");
        m.Clear();
        Check(m.Follow(1, 50) == 1, "merge: nor does another game's count");
    }

    static void PlayOutTests()
    {
        Check(ShownCommandRules.PlaysOut(1000, 1000, true, 900, 600), "play out: a deleted network shows on from an instant before it was deleted");
        Check(ShownCommandRules.PlaysOut(1000, 1099, true, 999, 600), "play out: up to that moment");
        Check(!ShownCommandRules.PlaysOut(1000, 1100, true, 1000, 600), "play out: and ends on it");
        Check(!ShownCommandRules.PlaysOut(1000, 1050, false, 1050, 600), "play out: a cleared clock or one at the present ends it");
        Check(!ShownCommandRules.PlaysOut(1000, 1000, true, 900, 0), "play out: nothing without kept history");
        Check(ShownCommandRules.PlaysOut(1000, 1600, true, 500, 600) && !ShownCommandRules.PlaysOut(1000, 1601, true, 500, 600),
            "play out: a held instant ends with the time history is kept");
        Check(!ShownCommandRules.PlaysOut(1000, 990, true, 900, 600), "play out: game time before the deletion ends it");
    }

    static void SiteTests()
    {
        var commandLock = new CommandLock(new WorldModelStore(null, _ => { }), null);
        var times = new ShownTimes(() => 0);
        commandLock.Take("modA", LockOptions.None, null, 0);
        ShownTimeResult Set(ShownTime t) => times.Set(commandLock, 7, ShownCamera.Command, true, t, "modA", 0);
        ShownTime From(string site, double until, bool restart)
        {
            var c = Clock(1000, 900, restart: restart);
            c.SiteKey = site;
            c.SiteUntilUt = until;
            return c;
        }
        Check(Set(From("near", double.NaN, true)) == ShownTimeResult.BadNumber && !times.HasClock(7), "site: one with no end given is refused");
        Check(Set(From(null, double.NaN, true)) == ShownTimeResult.Ok && times.SiteAt(7, 900) == null, "site: no site needs no end");
        Set(From("near", 950, true));
        Check(times.SiteAt(7, 949) == "near", "site: it is asked for until the instant shown gets there");
        Check(times.SiteAt(7, 950) == null && times.SiteAt(7, 949) == null, "site: and is then over");
        Set(From("near", 950, false));
        Check(times.SiteAt(7, 940) == null, "site: the same one sent again stays over");
        Set(From("near", 950, true));
        Check(times.SiteAt(7, 940) == "near", "site: a restart asks again");
        times.EndSite(7);
        Set(From("near", 950, false));
        Check(times.SiteAt(7, 940) == null, "site: one that could not show the craft is not asked for again");
        Set(From("near", 960, false));
        Check(times.SiteAt(7, 940) == "near", "site: a new end is a new request");
        Set(From("near", 960, false));
        Check(times.SiteAt(7, 940) == "near", "site: a repeat leaves one under way alone");
        Set(Clock(1000, 900));
        Check(times.SiteAt(7, 940) == null, "site: a clock without one ends it");
        Check(times.SiteAt(8, 940) == null, "site: another camera has none");
    }
}
