using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Kerbcast
{
    /* Where a frame's time went while a camera's first picture of an earlier moment was being made. */
    internal enum CostPart
    {
        Ground,
        Sites,
        Warm,
        Place,
        Prepare,
        /* Within Prepare, so left out of the sum. */
        StandInBuild,
        Galaxy,
        Scaled,
        Layers,
        Show,
        GroundDraw,
        Render,
        Publish,
    }

    /*
     * What the first picture of an earlier moment cost, once a scene: from
     * the frame ground or a recorded instant is first asked for until a few
     * frames after the first such picture goes out, or MaxFrames without one.
     * Each frame's measured parts are kept with the frame's own length, and
     * the costliest frame is reported in one line, so a run shows which part
     * of the one-off work stalled the game.
     */
    internal sealed class FirstPictureCost
    {
        public const int MaxFrames = 1800;
        public const int AfterPublished = 3;
        private static readonly int Parts = Enum.GetValues(typeof(CostPart)).Length;

        private readonly double[] _now = new double[Parts];
        private readonly double[] _worst = new double[Parts];
        private readonly double[] _first = new double[Parts];
        private readonly List<double> _frames = new List<double>();
        private double _worstMs = -1, _firstMs = double.NaN;
        private int _worstAt = -1, _publishedAt = -1;
        private bool _publishedNow;

        public bool Open { get; private set; }
        public bool Done { get; private set; }
        public uint Camera { get; private set; }

        /* Adds to this frame's part, while anything can still be reported. */
        public void Add(CostPart part, double ms)
        {
            if (!Done) _now[(int)part] += ms;
        }

        /* A camera, or 0 for none yet, starts the window, this frame included. */
        public void Begin(uint camera)
        {
            if (Done) return;
            Open = true;
            if (Camera == 0) Camera = camera;
        }

        /* A first picture of an earlier moment went out this frame. */
        public void Published(uint camera)
        {
            if (!Open || Done || _publishedAt >= 0) return;
            _publishedNow = true;
            if (Camera == 0) Camera = camera;
        }

        /* Closes the frame just ended, `frameMs` long. True once the window closes and Line can be logged. */
        public bool EndFrame(double frameMs)
        {
            if (Done) return false;
            if (!Open)
            {
                Array.Clear(_now, 0, Parts);
                return false;
            }
            int at = _frames.Count;
            _frames.Add(frameMs);
            if (at == 0)
            {
                _firstMs = frameMs;
                Array.Copy(_now, _first, Parts);
            }
            if (frameMs > _worstMs)
            {
                _worstMs = frameMs;
                _worstAt = at;
                Array.Copy(_now, _worst, Parts);
            }
            if (_publishedNow)
            {
                _publishedNow = false;
                _publishedAt = at;
            }
            Array.Clear(_now, 0, Parts);
            bool over = _publishedAt >= 0 ? at - _publishedAt >= AfterPublished : _frames.Count >= MaxFrames;
            if (over) Done = true;
            return over;
        }

        /* Milliseconds `part` took in the costliest frame. */
        public double WorstPart(CostPart part) => _worst[(int)part];
        public double WorstMs => _worstMs;
        public int WorstAt => _worstAt;
        public int PublishedAt => _publishedAt;

        /* The middle frame length of the window, for what an ordinary frame costs. */
        public double MedianMs
        {
            get
            {
                if (_frames.Count == 0) return double.NaN;
                var sorted = new List<double>(_frames);
                sorted.Sort();
                int n = sorted.Count;
                return n % 2 == 1 ? sorted[n / 2] : 0.5 * (sorted[n / 2 - 1] + sorted[n / 2]);
            }
        }

        public string Line(string extra = null)
        {
            var inv = CultureInfo.InvariantCulture;
            var s = new StringBuilder("[Kerbcast][PICTURE] event=first-picture-cost");
            s.Append(" cam=").Append(Camera.ToString(inv));
            s.Append(" frames=").Append(_frames.Count.ToString(inv));
            s.Append(" publishedAt=").Append(_publishedAt >= 0 ? _publishedAt.ToString(inv) : "none");
            s.Append(" worstAt=").Append(_worstAt.ToString(inv));
            double sum = Sum(_worst);
            s.Append(" totalMs=").Append(Ms(_worstMs));
            s.Append(" kerbcastMs=").Append(Ms(sum));
            s.Append(" otherMs=").Append(Ms(Math.Max(0, _worstMs - sum)));
            for (int i = 0; i < Parts; i++) s.Append(' ').Append(Name((CostPart)i)).Append("Ms=").Append(Ms(_worst[i]));
            s.Append(" medianFrameMs=").Append(Ms(MedianMs));
            s.Append(" firstFrameMs=").Append(Ms(_firstMs));
            s.Append(" firstKerbcastMs=").Append(Ms(Sum(_first)));
            if (!string.IsNullOrEmpty(extra)) s.Append(' ').Append(extra);
            return s.ToString();
        }

        private static double Sum(double[] parts)
        {
            double sum = 0;
            for (int i = 0; i < parts.Length; i++)
                if (i != (int)CostPart.StandInBuild) sum += parts[i];
            return sum;
        }

        private static string Name(CostPart part)
        {
            string n = part.ToString();
            return char.ToLowerInvariant(n[0]) + n.Substring(1);
        }

        private static string Ms(double ms) => double.IsNaN(ms) ? "none" : ms.ToString("F1", CultureInfo.InvariantCulture);
    }
}
