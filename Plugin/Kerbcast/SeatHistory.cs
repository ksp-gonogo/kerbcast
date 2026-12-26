using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /* One kerbal in one seat: the part by its persistentId and the seat's index in that part. */
    internal struct SeatRecord
    {
        /* The seat of a kerbal on EVA or in an external seat: it is in the craft but in no cabin. */
        public const byte OnFoot = 255;

        public string Kerbal;
        public uint Part;
        public byte Seat;
    }

    /* Who sat where on a craft from Ut until the next crew record. Its seats are in SeatHistory.Order. */
    internal sealed class CrewRecord
    {
        public double Ut;
        public SeatRecord[] Seats;

        /* Whether `kerbal` sits in one of the craft's seats, not on foot. */
        public bool Holds(string kerbal) => Find(kerbal) is byte seat && seat != SeatRecord.OnFoot;

        /* The seat `kerbal` has in the craft, OnFoot included, or null when it is not in it. */
        public byte? Find(string kerbal)
        {
            foreach (var s in Seats)
                if (string.Equals(s.Kerbal, kerbal, StringComparison.Ordinal)) return s.Seat;
            return null;
        }
    }

    /* What the record says of one kerbal at one instant. */
    internal enum SeatAnswer
    {
        /* The record does not reach the instant, or some craft then has no crew on record. */
        NoRecord,
        /* Every craft then has its crew on record, and the kerbal sat in none of them. */
        NotSeated,
        Seated,
    }

    /*
     * Who sat in which of one craft's seats over time. Only changes add a
     * record, and each record holds the whole crew, so a read is one search.
     */
    internal sealed class SeatHistory
    {
        /* Accounting sizes: a record with its array, and one seat with its place in it. */
        public const int RecordBytes = 48;
        public const int SeatBytes = 24;

        internal readonly List<CrewRecord> Records = new List<CrewRecord>();

        public long Bytes
        {
            get
            {
                long b = 0;
                foreach (var r in Records) b += CostOf(r);
                return b;
            }
        }

        public static long CostOf(CrewRecord r) => RecordBytes + (long)r.Seats.Length * SeatBytes;

        /* The order a record keeps its seats in, so two crews compare seat by seat. */
        public static int Order(SeatRecord a, SeatRecord b)
        {
            if (a.Part != b.Part) return a.Part.CompareTo(b.Part);
            if (a.Seat != b.Seat) return a.Seat.CompareTo(b.Seat);
            return string.CompareOrdinal(a.Kerbal, b.Kerbal);
        }

        public static bool Same(SeatRecord[] a, List<SeatRecord> b)
        {
            if (a.Length != b.Count) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i].Part != b[i].Part || a[i].Seat != b[i].Seat || !string.Equals(a[i].Kerbal, b[i].Kerbal, StringComparison.Ordinal)) return false;
            return true;
        }

        /*
         * The crew `seats`, in Order, at `ut`: kept only when it differs from
         * the crew in force then. A record at or after `ut` gives way to it, as
         * the later word on the same instant. Returns the bytes added.
         */
        public long Observe(double ut, List<SeatRecord> seats)
        {
            long delta = 0;
            if (Records.Count > 0)
            {
                var last = Records[Records.Count - 1];
                if (Same(last.Seats, seats)) return 0;
                if (last.Ut >= ut)
                {
                    delta -= CostOf(last);
                    Records.RemoveAt(Records.Count - 1);
                    if (Records.Count > 0 && Same(Records[Records.Count - 1].Seats, seats)) return delta;
                }
            }
            var r = new CrewRecord { Ut = ut, Seats = seats.ToArray() };
            Records.Add(r);
            return delta + CostOf(r);
        }

        /* A record read back from a save, in order after the last. */
        public void Restore(CrewRecord r) => Records.Add(r);

        /* The crew in force at `ut`; null before the first record. */
        public CrewRecord At(double ut)
        {
            int lo = 0, hi = Records.Count - 1;
            CrewRecord found = null;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (Records[mid].Ut <= ut) { found = Records[mid]; lo = mid + 1; }
                else hi = mid - 1;
            }
            return found;
        }

        /* The index of the record a read at `floor` starts from. */
        public int FirstAt(double floor)
        {
            int k = 0;
            while (k + 1 < Records.Count && Records[k + 1].Ut <= floor) k++;
            return k;
        }

        /* Drops what no read at or after `floor` needs, keeping the record in force there. */
        public void Trim(double floor)
        {
            int n = FirstAt(floor);
            if (n > 0) Records.RemoveRange(0, n);
        }

        /* Nothing after `ut` happened. */
        public void Rewind(double ut)
        {
            int c = Records.Count;
            while (c > 0 && Records[c - 1].Ut > ut) c--;
            if (c < Records.Count) Records.RemoveRange(c, Records.Count - c);
        }
    }
}
