using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Lanternfish.Player.Logic.Player;

sealed class Item {}
sealed class Row
{
    public Row(Item item) { Item = item; }
    public Item Item { get; }
}

static class Program
{
    // Adapted from baseline PlayerViewModel.FindQueueRow and ContainsReference.
    // Measure only target selection, NOT XAML notification, actual media or rendering.
    static IReadOnlyList<Row> Baseline(IReadOnlyList<Item> items, IReadOnlyList<Row> rows)
    {
        var target = new List<Row>(items.Count);
        foreach (var item in items)
        {
            Row? found = null;
            foreach (var row in rows)
            {
                if (!ReferenceEquals(row.Item, item)) continue;
                bool claimed = false;
                for (int i = 0; i < target.Count; i++)
                    if (ReferenceEquals(target[i], row)) { claimed = true; break; }
                if (claimed) continue;
                found = row;
                break;
            }
            target.Add(found ?? new Row(item));
        }
        return target;
    }

    static IReadOnlyList<Row> Current(IReadOnlyList<Item> items, IReadOnlyList<Row> rows, bool prior)
    {
        bool unchanged = items.Count == rows.Count;
        for (int i = 0; unchanged && i < items.Count; i++)
            unchanged = ReferenceEquals(items[i], rows[i].Item);
        if (unchanged) return rows;
        return prior
            ? Lanternfish.Validation.Prior.OccurrenceMatcher.Match(items, rows, row => row.Item, item => new Row(item))
            : OccurrenceMatcher.Match(items, rows, row => row.Item, item => new Row(item));
    }

    static (double MedianUs, long Bytes) Measure(Func<IReadOnlyList<Row>> f, int iterations)
    {
        // Warm both JIT and delegate paths before timing; allocations on the
        // calling thread only. No claims about native or Xbox memory.
        for (int i = 0; i < Math.Min(iterations, 5); i++) GC.KeepAlive(f());
        var times = new double[iterations];
        long bytes = 0;
        for (int i = 0; i < iterations; i++)
        {
            long alloc = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var result = f();
            long stop = Stopwatch.GetTimestamp();
            bytes += GC.GetAllocatedBytesForCurrentThread() - alloc;
            GC.KeepAlive(result);
            times[i] = (stop - start) * 1000000.0 / Stopwatch.Frequency;
        }
        Array.Sort(times);
        return (times[times.Length / 2], bytes / iterations);
    }

    static void Main()
    {
        foreach (int n in new[] { 100, 1000, 5000, 10000 })
        foreach (string scenario in new[] { "unchanged", "reversed-distinct", "reversed-duplicates" })
        {
            // Fixed input and deterministic repetition of each track for duplicate case.
            var unique = Enumerable.Range(0, scenario == "reversed-duplicates" ? n / 4 : n)
                .Select(_ => new Item()).ToArray();
            var rows = Enumerable.Range(0, n).Select(i => new Row(unique[i % unique.Length])).ToArray();
            var items = rows.Select(r => r.Item).ToArray();
            if (scenario != "unchanged") Array.Reverse(items);
            var expected = Baseline(items, rows);
            foreach (bool prior in new[] { true, false })
            {
                var actual = Current(items, rows, prior);
                if (actual.Count != expected.Count || !actual.Zip(expected).All(pair => ReferenceEquals(pair.First, pair.Second)))
                    throw new Exception("Occurrence identity mismatch");
            }
            var baseline = Measure(() => Baseline(items, rows), n >= 5000 ? 3 : 7);
            var previous = Measure(() => Current(items, rows, true), 31);
            var improved = Measure(() => Current(items, rows, false), 31);
            Console.WriteLine(JsonSerializer.Serialize(new {
                n, scenario, baseline_us = baseline.MedianUs, baseline_bytes = baseline.Bytes,
                previous_us = previous.MedianUs, previous_bytes = previous.Bytes,
                improved_us = improved.MedianUs, improved_bytes = improved.Bytes
            }));
        }
    }
}
