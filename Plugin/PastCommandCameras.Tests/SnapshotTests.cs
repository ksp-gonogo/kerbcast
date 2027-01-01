using Kerbcast;
using Kerbcast.Api;

static partial class Program
{
    static long s_frame;

    static WorldModelView Frame(WorldModelStore s, double ut) => s.Capture(++s_frame, ut);

    static WorldModelBuilder Listed(IWorldModelPublisher p, long seq, double knowledgeUt)
    {
        var b = p.Begin(seq, 1, knowledgeUt);
        b.Scope("home");
        b.Listed(1);
        b.BindSite("KSC", "home");
        return b;
    }

    static void SnapshotTests()
    {
        {
            var store = new WorldModelStore(null, _ => { }) { KeepS = () => 100 };
            Frame(store, 1000);
            Check(store.TryViewAt(990, out var early) && early.Mode == WorldModelMode.Truth,
                "snapshots: before the first view kept, truth still answers");
            var pub = store.Attach("modA");
            Frame(store, 1010);
            pub.Publish(Listed(pub, 1, 1010), out _);
            var first = Frame(store, 1020).Snapshot;
            pub.Publish(Listed(pub, 2, 1030), out _);
            var second = Frame(store, 1030).Snapshot;
            Frame(store, 1040);
            Check(first != null && second != null && first != second, "snapshots: two publishes read as two snapshots");
            Check(store.TryViewAt(1005, out var v0) && v0.Mode == WorldModelMode.Truth, "snapshots: an instant before the attach reads truth");
            Check(store.TryViewAt(1015, out var v1) && v1.Mode == WorldModelMode.Waiting, "snapshots: between the attach and the first publish, every craft unknown");
            Check(store.TryViewAt(1025, out var v2) && ReferenceEquals(v2.Snapshot, first), "snapshots: an instant reads the snapshot feeds read then");
            Check(store.TryViewAt(1030, out var v3) && ReferenceEquals(v3.Snapshot, second), "snapshots: from the frame a snapshot is first read, it answers");
            Check(store.TryViewAt(1039, out var v4) && ReferenceEquals(v4.Snapshot, second), "snapshots: a later instant reads the latest");
            Check(first.Kept && second.Kept, "snapshots: kept snapshots are marked, so the pool never refills them");
        }
        {
            var store = new WorldModelStore(null, _ => { }) { KeepS = () => 50 };
            var pub = store.Attach("modA");
            for (int i = 0; i < 20; i++)
            {
                pub.Publish(Listed(pub, i + 1, 1000 + 10 * i), out _);
                Frame(store, 1000 + 10 * i);
            }
            Check(store.PastViews <= 7, $"snapshots: views older than the keep are let go ({store.PastViews} kept)");
            Check(store.TryViewAt(1190 - 50, out var edge) && edge.Snapshot != null && edge.Snapshot.KnowledgeUt == 1140,
                "snapshots: the view in force at the keep's start stays");
            Check(!store.TryViewAt(1000, out _), "snapshots: a model's instant past the keep has no record");
        }
        {
            var store = new WorldModelStore(null, _ => { }) { KeepS = () => 100 };
            var pub = store.Attach("modA");
            pub.Publish(Listed(pub, 1, 1000), out _);
            Frame(store, 1000);
            pub.Publish(Listed(pub, 2, 1050), out _);
            Frame(store, 1050);
            Frame(store, 1020);
            Check(store.TryViewAt(1010, out var before) && before.Snapshot != null && before.Snapshot.Sequence == 1
                && store.TryViewAt(1060, out var after) && after.Mode == WorldModelMode.Stale,
                "snapshots: game time going back forgets what was read after it, and what follows reads stale");
        }
        {
            var store = new WorldModelStore(null, _ => { });
            Frame(store, 1000);
            Check(!store.TryViewAt(1000, out _) && store.PastViews == 0, "snapshots: with no keep, nothing is kept");
            var pub = store.Attach("modA");
            for (int i = 0; i < 12; i++)
            {
                pub.Publish(Listed(pub, i + 1, 1000 + i), out _);
                Frame(store, 1000 + i);
            }
            Check(store.Allocated <= WorldModelStore.PoolCap + 2, $"snapshots: with no keep the pool still recycles ({store.Allocated} made)");
        }
    }
}
