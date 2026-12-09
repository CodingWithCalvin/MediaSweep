using System.Diagnostics;

namespace MediaSweep;

/// <summary>Single-line console progress with rate and ETA.</summary>
public sealed class ProgressBar : IDisposable
{
    private readonly string _label;
    private readonly int _total;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly Timer _timer;
    private readonly bool _interactive = !Console.IsOutputRedirected;
    private readonly Lock _gate = new();
    private int _done;
    private long _lastPrintMs = -1;

    public ProgressBar(string label, int total)
    {
        _label = label;
        _total = total;
        _timer = new Timer(_ => Render(false), null, 0, 250);
    }

    public void Tick() => Interlocked.Increment(ref _done);

    public void Dispose()
    {
        _timer.Dispose();
        Render(true);
        if (_interactive) Console.WriteLine();
    }

    private void Render(bool final)
    {
        lock (_gate)
        {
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
