using System.Diagnostics;
using System.Text;

namespace Gopaint.App.Dev;

/// <summary>Cheap named timers for profiling the paint loop (dev builds; printed by --perf runs).</summary>
public static class DevStats
{
    private sealed class Counter
    {
        public double TotalMs, MaxMs;
        public long Count;
    }

    private static readonly System.Collections.Generic.Dictionary<string, Counter> Counters = new();

    public static bool Enabled { get; set; }

    public static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    public static void Stop(string name, long start)
    {
        if (!Enabled) return;
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (!Counters.TryGetValue(name, out var c)) Counters[name] = c = new Counter();
        c.TotalMs += ms;
        c.Count++;
        if (ms > c.MaxMs) c.MaxMs = ms;
    }

    public static string Report()
    {
        var sb = new StringBuilder();
        foreach (var (name, c) in Counters)
            sb.AppendLine($"  {name,-22} n={c.Count,6}  total={c.TotalMs,8:0.0}ms  avg={c.TotalMs / c.Count,7:0.000}ms  max={c.MaxMs,7:0.00}ms");
        return sb.ToString();
    }

    public static void Reset() => Counters.Clear();
}
