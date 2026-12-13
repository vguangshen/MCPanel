namespace MCPanel;

// Model the lower envelope of private bytes, not the CLR live heap.
// A single burst, a cache-size step or a monitoring gap must not predict exhaustion.
internal sealed class ExpressMemoryTrend
{
    private const int Intervals = 20;
    private readonly Queue<double> _lows = new();
    private DateTime? _start;
    private DateTime _last;
    private double _low;
    private int _confirmations;
    internal double? MbPerMinute { get; private set; }
    internal int? SecondsLeft { get; private set; }
    internal bool Imminent => _confirmations >= 2;

    internal void Observe(DateTime now, double mb, int limit)
    {
        if (_start == null || now < _last || (now - _last).TotalSeconds > 15)
        {
            _lows.Clear();
            _start = now;
            _low = mb;
            Reset();
        }
        _last = now;
        if (mb < limit * .80) _confirmations = 0;
        if ((now - _start.Value).TotalSeconds < 15)
        {
            _low = Math.Min(_low, mb);
            return;
        }
        _start = _start.Value.AddSeconds(15);
        _lows.Enqueue(_low);
        _low = mb;
        if (_lows.Count < Intervals) return;
        if (_lows.Count > Intervals) _lows.Dequeue();

        var values = _lows.ToArray();
        var slope = Slope(values, 0, Intervals);
        // Require growth on both sides of the window as well as recently.
        // Use the slower of the long and recent rates to avoid extrapolating a burst.
        var recent = Slope(values, 12, 20);
        var rate = Math.Min(slope, recent);
        if (rate < Math.Max(1, limit * .002) || Slope(values, 0, 10) < rate * .25 ||
            Slope(values, 10, 20) < rate * .25 || values[19] <= values[15] ||
            mb < values[19] - rate * .5)
        {
            Reset();
            return;
        }
        MbPerMinute = rate;
        var baseline = Math.Min(mb, values[19]);
        SecondsLeft = (int)Math.Ceiling(Math.Max(0, limit - baseline) * 60 / rate);
        _confirmations = baseline >= limit * .8 && SecondsLeft <= 120 ? Math.Min(2, _confirmations + 1) : 0;
    }

    private void Reset()
    {
        MbPerMinute = null;
        SecondsLeft = null;
        _confirmations = 0;
    }

    // Theil–Sen median pairwise slope. At most 190 slopes per evaluation.
    private static double Slope(double[] values, int from, int end)
    {
        var slopes = new List<double>();
        for (int i = from; i < end; i++)
            for (int j = i + 1; j < end; j++)
                slopes.Add(4 * (values[j] - values[i]) / (j - i));
        slopes.Sort();
        return (slopes[(slopes.Count - 1) / 2] + slopes[slopes.Count / 2]) / 2;
    }
}
