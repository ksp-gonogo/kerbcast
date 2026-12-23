using System;

namespace Kerbcast
{
    /*
     * Up to three values over game time, kept as the corners of straight
     * lines. A value that stays put or moves steadily costs two corners
     * however long it does so; every sample taken stays within the tolerance
     * of the line read back. Stretches with nothing recorded are marked, and a
     * read inside one says so.
     */
    internal sealed class MotionLine
    {
        /* The slopes from the last fixed corner that pass every sample since it. */
        private struct Door
        {
            private double _lo, _hi;

            public static Door Open => new Door { _lo = double.NegativeInfinity, _hi = double.PositiveInfinity };
            public bool Passes(double slope) => slope >= _lo && slope <= _hi;

            public void Narrow(double rise, double tolerance, double dt)
            {
                _lo = Math.Max(_lo, (rise - tolerance) / dt);
                _hi = Math.Min(_hi, (rise + tolerance) / dt);
            }
        }

        private readonly int _channels;
        private double[] _t;
        private float[] _v;
        private Door _a, _b, _c;
        /* The newest corner is fixed: the next sample starts a line from it. */
        private bool _fixed = true;

        public MotionLine(int channels, int capacity = 2)
        {
            _channels = channels;
            _t = new double[capacity];
            _v = new float[capacity * channels];
        }

        /* The size a line grown a sample at a time has when it holds this many. */
        public static int CapacityFor(int corners)
        {
            int n = 2;
            while (n < corners) n *= 2;
            return n;
        }

        public int Count { get; private set; }
        public int Capacity => _t.Length;
        public double FirstUt => _t[0];
        public double LastUt => _t[Count - 1];
        /* Nothing is recorded after the newest corner. */
        public bool Closed => Count == 0 || float.IsNaN(_v[(Count - 1) * _channels]);

        public double UtAt(int i) => _t[i];
        public float ValueAt(int i, int channel) => channel < _channels ? _v[i * _channels + channel] : 0;

        /* A sample at `ut`, joined to the one before by a straight line. One older than the newest is ignored. Returns whether any read changed. */
        public bool Push(double ut, float a, float b, float c, float tolA, float tolB, float tolC)
        {
            if (Closed) return Start(ut, a, b, c);
            int last = Count - 1;
            double dt = ut - _t[last];
            if (dt < 0) return false;
            if (dt == 0)
            {
                if (Math.Abs(a - ValueAt(last, 0)) <= tolA && Math.Abs(b - ValueAt(last, 1)) <= tolB && Math.Abs(c - ValueAt(last, 2)) <= tolC) return false;
                return Jump(ut, a, b, c);
            }
            if (!_fixed)
            {
                int from = last - 1;
                double span = ut - _t[from];
                double ra = a - ValueAt(from, 0), rb = b - ValueAt(from, 1), rc = c - ValueAt(from, 2);
                if (_a.Passes(ra / span) && _b.Passes(rb / span) && _c.Passes(rc / span))
                {
                    bool same = Same(from, a, b, c) && Same(last, a, b, c);
                    Set(last, ut, a, b, c);
                    Narrow(ra, rb, rc, tolA, tolB, tolC, span);
                    return !same;
                }
            }
            bool held = Same(last, a, b, c);
            double begin = _t[last];
            double da = a - ValueAt(last, 0), db = b - ValueAt(last, 1), dc = c - ValueAt(last, 2);
            Add(ut, a, b, c);
            _a = _b = _c = Door.Open;
            Narrow(da, db, dc, tolA, tolB, tolC, ut - begin);
            _fixed = false;
            return !held;
        }

        /* The values became these at `ut` at once, holding their last ones until then. */
        public bool Jump(double ut, float a, float b, float c)
        {
            if (Closed) return Start(ut, a, b, c);
            int last = Count - 1;
            if (ut < _t[last]) return false;
            if (Same(last, a, b, c)) return Push(ut, a, b, c, 0, 0, 0);
            if (ut > _t[last]) Push(ut, ValueAt(last, 0), ValueAt(last, 1), ValueAt(last, 2), 0, 0, 0);
            last = Count - 1;
            /* A second jump at one instant: the later one stands. */
            if (last > 0 && _t[last - 1] == ut) Set(last, ut, a, b, c);
            else Add(ut, a, b, c);
            _fixed = true;
            return true;
        }

        /* Nothing is recorded after the newest corner until the next sample. */
        public void Close()
        {
            if (Closed) return;
            Add(LastUt, float.NaN, float.NaN, float.NaN);
            _fixed = true;
        }

        /* The newest values held until `ut`, and nothing is recorded after. A line that already reaches past `ut` only closes. */
        public void CloseAt(double ut)
        {
            if (Count == 0) return;
            if (LastUt < ut)
            {
                if (Closed) Count--;
                if (Count == 0) return;
                int last = Count - 1;
                Add(ut, ValueAt(last, 0), ValueAt(last, 1), ValueAt(last, 2));
            }
            Close();
        }

        private bool Start(double ut, float a, float b, float c)
        {
            if (Count > 0 && ut < LastUt) return false;
            Add(ut, a, b, c);
            _fixed = true;
            return true;
        }

        /*
         * The values at `ut`, and the stretch from `from` until `until` over
         * which they stay the same, empty while they move. False where nothing
         * is recorded. After the newest corner of an open line the last values
         * stand.
         */
        public bool TryRead(double ut, out float a, out float b, out float c, out double from, out double until)
        {
            a = b = c = 0;
            int i = Find(ut);
            from = i >= 0 ? _t[i] : double.NegativeInfinity;
            until = i + 1 < Count ? _t[i + 1] : double.PositiveInfinity;
            if (i < 0) return false;
            if (float.IsNaN(_v[i * _channels]))
            {
                /* The closing instant itself is still recorded. */
                if (ut > _t[i] || i == 0) return false;
                i--;
                until = ut;
            }
            a = ValueAt(i, 0);
            b = ValueAt(i, 1);
            c = ValueAt(i, 2);
            if (i + 1 >= Count) return true;
            float na = ValueAt(i + 1, 0);
            if (float.IsNaN(na) || Same(i + 1, a, b, c))
            {
                /* The newest corner of an open line only marks how long the values have held. */
                if (i + 2 == Count && !float.IsNaN(na)) until = double.PositiveInfinity;
                return true;
            }
            double span = _t[i + 1] - _t[i];
            if (!(span > 0)) return true;
            float s = (float)((ut - _t[i]) / span);
            a += (na - a) * s;
            b += (ValueAt(i + 1, 1) - b) * s;
            c += (ValueAt(i + 1, 2) - c) * s;
            from = until = ut;
            return true;
        }

        /* The first corner a read at `ut` needs. */
        public int FirstAt(double ut) => Math.Max(0, Find(ut));

        /* The last corner at or before `ut`, or -1. */
        private int Find(double ut)
        {
            int lo = 0, hi = Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (_t[mid] <= ut) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return found;
        }

        /* Drops what no read from `floor` on needs. */
        public void Trim(double floor)
        {
            int n = Find(floor);
            if (n >= 0 && n == Count - 1 && Closed && floor > _t[n]) n = Count;
            if (n > 0) RemoveFirst(n);
        }

        public void RemoveFirst(int n)
        {
            Array.Copy(_t, n, _t, 0, Count - n);
            Array.Copy(_v, n * _channels, _v, 0, (Count - n) * _channels);
            Count -= n;
            if (Count < 2) _fixed = true;
        }

        /* Nothing after `ut` happened. */
        public void Rewind(double ut)
        {
            if (Count == 0 || LastUt <= ut) return;
            bool open = TryRead(ut, out float a, out float b, out float c, out _, out _);
            Count = Find(ut) + 1;
            _fixed = true;
            if (open && Count > 0 && !Closed && LastUt < ut) Add(ut, a, b, c);
        }

        /* The same corners fitted again at a wider tolerance. */
        public void Refit(float tolA, float tolB, float tolC)
        {
            int n = Count;
            var t = _t;
            var v = _v;
            _t = new double[t.Length];
            _v = new float[v.Length];
            Count = 0;
            _fixed = true;
            for (int i = 0; i < n; i++)
            {
                float a = v[i * _channels];
                if (float.IsNaN(a)) { Close(); continue; }
                Push(t[i], a, _channels > 1 ? v[i * _channels + 1] : 0, _channels > 2 ? v[i * _channels + 2] : 0, tolA, tolB, tolC);
            }
        }

        /* A corner read back from a save, in order. */
        public void Restore(double ut, float a, float b, float c)
        {
            Add(ut, a, b, c);
            _fixed = true;
        }

        private bool Same(int i, float a, float b, float c) => ValueAt(i, 0) == a && ValueAt(i, 1) == b && ValueAt(i, 2) == c;

        private void Narrow(double ra, double rb, double rc, float tolA, float tolB, float tolC, double dt)
        {
            _a.Narrow(ra, tolA, dt);
            _b.Narrow(rb, tolB, dt);
            _c.Narrow(rc, tolC, dt);
        }

        private void Add(double ut, float a, float b, float c)
        {
            if (Count == _t.Length)
            {
                Array.Resize(ref _t, Count * 2);
                Array.Resize(ref _v, Count * 2 * _channels);
            }
            Set(Count++, ut, a, b, c);
        }

        private void Set(int i, double ut, float a, float b, float c)
        {
            _t[i] = ut;
            _v[i * _channels] = a;
            if (_channels > 1) _v[i * _channels + 1] = b;
            if (_channels > 2) _v[i * _channels + 2] = c;
        }
    }
}
