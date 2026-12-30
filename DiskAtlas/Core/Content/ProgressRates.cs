namespace DiskAtlas.Core.Content;

internal sealed class StableStageRate
{
    private bool _hasValue;
    private double _display;

    internal static double Bound(double seconds) =>
        double.IsFinite(seconds) ? Math.Clamp(seconds, 1.0, 31536000.0) : 1.0;

    internal double Update(double raw, double elapsed)
    {
        raw = Bound(raw);
        if (!_hasValue)
        {
            _hasValue = true;
            return _display = raw;
        }
        double decayed = Math.Max(1.0, _display - Math.Max(0.0, elapsed));
        double alpha = raw < decayed ? 0.36 : 0.48;
        return _display = Bound(decayed + (raw - decayed) * alpha);
    }
}

internal sealed class PhaseClock(double seededSeconds, double priorWeight)
{
    private double _expected = seededSeconds;
    private long _done;

    internal double PerItem => _expected;

    internal void Add(long items, double seconds)
    {
        if (items <= 0 || seconds <= 0.0) return;
        double observed = seconds / items;
        double weight = Math.Clamp(items / (priorWeight + _done + items), 0.12, 0.6);
        _expected += weight * (observed - _expected);
        _done += items;
    }

    internal double Seconds(long pending) => Math.Max(0L, pending) * _expected;
}

internal sealed class PositionProgressWork
{
    private const long BasePerDocument = 8192L;

    private readonly PhaseClock _secondsPerUnit = new(3.9736429850260414E-08, 12582912.0);
    private readonly PhaseClock _termsPerUnit = new(0.18, 25165824.0);
    private readonly PhaseClock _secondsPerTerm = new(2.5E-07, 3000000.0);

    private int _samples;
    private bool _validDensity;

    internal bool Calibrating => _samples < 4;

    internal double StartupEstimate(long documents, long rawBytes)
    {
        double baseline = Units(documents, rawBytes) / 52428800.0;
        double blend = Math.Min(1.0, _samples / 4.0);
        return baseline * (1.0 - blend) + Estimate(documents, rawBytes) * blend;
    }

    internal void Record(long documents, long rawBytes, long terms, double seconds)
    {
        if (documents <= 0 || seconds <= 0.0) return;
        long units = Units(documents, rawBytes);
        _secondsPerUnit.Add(units, seconds);
        if (terms > 0)
        {
            long weightedTerms = terms + 256 * documents;
            _termsPerUnit.Add(units, weightedTerms);
            _secondsPerTerm.Add(weightedTerms, seconds);
            _validDensity = true;
        }
        _samples++;
    }

    internal double Estimate(long documents, long rawBytes)
    {
        long pending = Units(documents, rawBytes);
        double byUnits = _secondsPerUnit.Seconds(pending);
        if (!_validDensity) return byUnits;
        double byTerms = _termsPerUnit.Seconds(pending) * _secondsPerTerm.PerItem;
        return byUnits * 0.7 + Math.Clamp(byTerms, byUnits * 0.4, byUnits * 2.5) * 0.3;
    }

    private static long Units(long docs, long bytes) => Math.Max(0L, docs) * BasePerDocument + Math.Max(0L, bytes);
}

internal sealed class ObservedStageRate
{
    private readonly double[] _window = new double[7];
    private int _windowCount;
    private int _windowNext;
    private double _boundary;
    private double _lastSeconds;
    private long _boundaryDone;
    private long _lastDone;

    internal double ItemsPerSecond
    {
        get
        {
            if (_lastDone <= 0 || _lastSeconds <= 0.0) return 0.0;
            double overall = _lastSeconds / _lastDone;
            if (_windowCount < 2) return 1.0 / overall;
            Span<double> sorted = stackalloc double[7];
            _window.AsSpan(0, _windowCount).CopyTo(sorted);
            sorted[.._windowCount].Sort();
            double median = sorted[_windowCount / 2];
            return 1.0 / Math.Max(1E-06, 0.2 * overall + 0.8 * median);
        }
    }

    internal bool HasObservation => _lastSeconds >= 0.2 && _lastDone > 0;

    internal void Observe(long done, double activeSeconds)
    {
        if (done <= _lastDone || !double.IsFinite(activeSeconds) || activeSeconds <= _lastSeconds) return;
        _lastDone = done;
        _lastSeconds = activeSeconds;
        double dt = activeSeconds - _boundary;
        if (dt < 1.8) return;
        long delta = done - _boundaryDone;
        if (delta > 0)
        {
            _window[_windowNext] = dt / delta;
            _windowNext = (_windowNext + 1) % _window.Length;
            _windowCount = Math.Min(_windowCount + 1, _window.Length);
            _boundary = activeSeconds;
            _boundaryDone = done;
        }
    }

    internal double Remaining(long left, double stageSeed)
    {
        double rate = ItemsPerSecond;
        if (left <= 0) return 1.0;
        if (!HasObservation || rate <= 0.0) return StableStageRate.Bound(stageSeed);
        return StableStageRate.Bound(left / rate);
    }
}

internal sealed class ExtractionStageRate
{
    private readonly ObservedStageRate _items = new();
    private readonly ObservedStageRate _work = new();
    private long _worked;

    internal double ItemsPerSecond => _items.ItemsPerSecond;
    internal bool HasObservation => _items.HasObservation && _worked >= 8;

    internal static long EstimateUnits(int group, long bytes)
    {
        long clamped = Math.Clamp(bytes, 0L, 80_000_004L);
        return group switch
        {
            0 => 520L,
            1 => 720 + clamped / 105,
            2 => 6700 + clamped / 32,
            3 => 9400 + clamped / 25,
            4 => 3300 + clamped / 27,
            _ => 1350 + clamped / 66,
        };
    }

    internal void Observe(long done, long weightedDone, double activeSeconds)
    {
        _worked = Math.Max(_worked, done);
        _items.Observe(done, activeSeconds);
        _work.Observe(weightedDone, activeSeconds);
    }

    internal double Remaining(long done, long total, long weightedDone, long weightedTotal, double initial)
    {
        long leftItems = Math.Max(0L, total - done);
        long leftWork = Math.Max(0L, weightedTotal - weightedDone);
        if (leftItems == 0L) return 1.0;
        double seed = StableStageRate.Bound(initial * leftWork / Math.Max(1L, weightedTotal));
        if (!HasObservation || !_work.HasObservation || leftWork <= 0) return seed;
        double byItems = _items.Remaining(leftItems, seed);
        double byWork = _work.Remaining(leftWork, seed);
        if (total < 100_000) return byWork;
        double frac = Math.Min(1.0, (double)done / Math.Max(total, 1L));
        double spread = 1.55 + 2.45 * Math.Min(1.0, frac / 0.3);
        return Math.Clamp(byWork, byItems / spread, byItems * spread);
    }
}

internal sealed class FairParserLane<T, H>(Action<List<T>, bool> process, Func<H, T> resolve)
{
    internal const int HeavySlots = 8;
    private const int LightSlots = 768;
    private const long LightBytes = 4L * 1024 * 1024;
    private const long HeavyBytes = 32L * 1024 * 1024;

    private List<T> _light = new(LightSlots);
    private readonly Queue<(H Entry, long Cost)> _heavy = new(HeavySlots);
    private long _weight;
    private bool _loneDue;

    internal bool LightEmpty => _light.Count == 0;
    internal int WaitingHeavy => _heavy.Count;

    internal void Light(T entry, long cost)
    {
        if (_weight + cost > LightBytes) FlushLight();
        _light.Add(entry);
        _weight += cost;
        if (_light.Count == LightSlots || _weight >= LightBytes) FlushLight();
    }

    internal void Heavy(H entry, long cost)
    {
        _heavy.Enqueue((entry, cost));
        if (_heavy.Count == HeavySlots)
        {
            if (LightEmpty) ServeHeavy();
            else FlushLight();
        }
    }

    internal void Finish()
    {
        FlushLight();
        while (_heavy.Count != 0) ServeHeavy();
    }

    private void FlushLight()
    {
        if (LightEmpty) return;
        var batch = _light;
        _light = new List<T>(LightSlots);
        _weight = 0L;
        process(batch, false);
        if (_heavy.Count >= 2 || _loneDue) ServeHeavy();
        if (_heavy.Count >= 3) ServeHeavy();
        _loneDue = _heavy.Count == 1;
    }

    private void ServeHeavy()
    {
        if (!_heavy.TryDequeue(out var first)) return;
        var batch = new List<T>(2) { resolve(first.Entry) };
        if (_heavy.TryPeek(out var next) && next.Cost <= HeavyBytes - first.Cost)
            batch.Add(resolve(_heavy.Dequeue().Entry));
        process(batch, true);
    }
}

