using System.Diagnostics;

namespace MediaSweep;

/// <summary>Tracks a parallel stage for the app or renders it in the console with rate and ETA.</summary>
public sealed class ProgressBar : IDisposable
{
    private readonly string _label;
    private readonly int _total;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly Timer? _timer;
    private readonly bool _interactive;
    private readonly Action<ScanProgress>? _progress;
    private readonly Lock _gate = new();
    private int _done;
    private bool _finished;
    private long _lastPrintMs = -1;

    public ProgressBar(string label, int total, Action<ScanProgress>? progress = null)
    {
        _label = progress is null ? label.ToLowerInvariant() : label;
        _total = total;
        _progress = progress;
        if (progress is not null)
        {
            progress(new(label, 0, total));
            return;
        }

        _interactive = !Console.IsOutputRedirected;
        _timer = new Timer(_ => Render(false), null, 0, 250);
    }

    public void Tick()
    {
        if (_progress is null)
        {
            Interlocked.Increment(ref _done);
            return;
        }

        // Publish in order even when several workers finish at once.
        lock (_gate)
        {
            _done++;
            var ms = _sw.ElapsedMilliseconds;
            if (_done < _total && ms - _lastPrintMs < 100) return;
            _lastPrintMs = ms;
            _progress(new(_label, _done, _total));
        }
    }

    public void Dispose()
    {
        if (_timer is null) return;
        _timer.Dispose();
        Render(true);
        if (_interactive) Console.WriteLine();
    }

    private void Render(bool final)
    {
        lock (_gate)
        {
            if (_finished) return;
            _finished = final;
            long ms = _sw.ElapsedMilliseconds;
            if (!_interactive && !final && ms - _lastPrintMs < 10_000) return;
            _lastPrintMs = ms;

            int done = Volatile.Read(ref _done);
            double pct = _total == 0 ? 100 : done * 100.0 / _total;
            double rate = done / Math.Max(0.001, _sw.Elapsed.TotalSeconds);
            string eta = rate > 0 && done < _total ? Fmt(TimeSpan.FromSeconds((_total - done) / rate)) : "--";
            string line = final
                ? $"  {_label}: {done:N0}/{_total:N0} in {Fmt(_sw.Elapsed)}"
                : $"  {_label}: {done:N0}/{_total:N0} ({pct:0}%)  {rate:0.0}/s  ETA {eta}";

            if (_interactive) Console.Write("\r" + line.PadRight(Math.Max(0, Console.WindowWidth - 1)));
            else Console.WriteLine(line);
        }
    }

    public static string Fmt(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m{t.Seconds:00}s" : $"{t.TotalSeconds:0.0}s";
}
