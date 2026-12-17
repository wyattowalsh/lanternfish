using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Lanternfish.Core.Sources;
using Lanternfish.Playback;
using Windows.Media.Core;

internal static partial class Program
{
    private static readonly Func<Task>[] LifetimeCases =
    {
        RemoveBeforeBind, RemoveDuringBind, NoObsoleteFallback, NoObsoleteStartFallback,
        SwapDuringBind, DuplicateOccurrences, NoItemBacklink, NoQueueBacklink, MultiSourceWithoutScan,
        RetryAfterFailure, SynchronousAutoPlay, ReentrantReplacement, CurrentWinner, DisposeDuringBind,
        ReportExhaustion, EagerFallback, QueueOrderAfterEdits
    };

    private static async Task RemoveBeforeBind()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("two"), Entry("three") });
        var binder = engine.NativePlayer.Source.Items[1].Source.Binder!;
        Check(engine.RemoveAt(1), "remove");
        var args = binder.Bind();
        Check(args.CompleteCalled && args.Uri == null && source.Calls == 1, "removed request contacted source");
        CheckQueue(engine, "one", "three");
    }

    private static async Task RemoveDuringBind()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("blocked"), Entry("three") });
        var args = engine.NativePlayer.Source.Items[1].Source.Binder!.Bind();
        Check(engine.RemoveAt(1), "remove");
        source.Blocked.SetResult(Source.Url);
        await args.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(args.Uri == null && args.File == null, "removed slot published result");
        CheckQueue(engine, "one", "three");
    }

    private static async Task NoObsoleteFallback()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("blocked", "stale") });
        var args = engine.NativePlayer.Source.Items[1].Source.Binder!.Bind();
        await engine.SetQueueAsync(new[] { Entry("replacement") });
        source.Blocked.SetException(new Exception("late"));
        await args.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(source.Calls == 3 && args.Uri == null, "retired binder walked another source");
    }

    private static async Task NoObsoleteStartFallback()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var initial = engine.SetQueueAsync(new[] { Entry("blocked", "stale") });
        await engine.SetQueueAsync(new[] { Entry("replacement") });
        source.Blocked.SetException(new Exception("late"));
        Check((await initial).QueuedCount == 0 && source.Calls == 2, "obsolete start walked another source");
    }

    private static async Task SwapDuringBind()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("blocked", "backup") });
        engine.JumpTo(1);
        var binder = engine.NativePlayer.Source.Items[1].Source.Binder!;
        var args = binder.Bind();
        engine.NativePlayer.Fail();
        Check(engine.Queue[1].Id == "backup", "no swap");
        source.Blocked.SetResult(Source.Url);
        await args.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var retired = binder.Bind();
        Check(retired.CompleteCalled && args.Uri == null && retired.Uri == null && source.Calls == 3 &&
            engine.Queue[1].Id == "backup", "superseded binder outlived runtime swap");
    }

    private static async Task DuplicateOccurrences()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var same = Entry("dead", "winner");
        await engine.SetQueueAsync(new[] { Entry("one"), same, same, same });
        var items = engine.NativePlayer.Source.Items;
        var binder = items[2].Source.Binder!;
        var retired = items[1].Source.Binder!;
        Check(engine.RemoveAt(1) && engine.Move(1, 2), "edit");
        var a = retired.Bind();
        var b = binder.Bind();
        Check(a.Uri == null && b.Uri == Source.Url && a.CompleteCalled && b.CompleteCalled &&
            engine.Queue[1] == same.Primary && engine.Queue[2] == same.Candidates[1] &&
            engine.CandidatesAt(1) == same.Candidates && source.Calls == 3, "duplicate occurrence alias");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (MediaBinder Binder, WeakReference Item, WeakReference Engine) Detached()
    {
        var engine = new PlaybackEngine(new[] { new Source() });
        engine.SetQueueAsync(new[] { Entry("first"), Entry("second") }).GetAwaiter().GetResult();
        var item = engine.NativePlayer.Source.Items[1];
        var binder = item.Source.Binder!;
        Check(engine.RemoveAt(1), "remove");
        engine.Dispose();
        return (binder, new WeakReference(item), new WeakReference(engine));
    }
    private static Task NoItemBacklink()
    {
        var state = Detached();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!state.Item.IsAlive, "held binder roots retired media item");
        GC.KeepAlive(state.Binder);
        return Task.CompletedTask;
    }
    private static Task NoQueueBacklink()
    {
        var state = Detached();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!state.Engine.IsAlive, "held binder roots disposed engine");
        GC.KeepAlive(state.Binder);
        return Task.CompletedTask;
    }
    private static async Task MultiSourceWithoutScan()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("dead", "two"), Entry("dead", "dead") });
        var items = engine.NativePlayer.Source.Items;
        items.Lookups = 0;
        var winner = items[1].Source.Binder!.Bind();
        var failed = items[2].Source.Binder!.Bind();
        Check(winner.Uri == Source.Url && engine.Queue[1].Id == "two" && failed.CompleteCalled &&
            engine.CandidatesAt(2).Count == 0 && items.Lookups == 0, "binding scanned native list or lost failover");
    }
    private static async Task RetryAfterFailure()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var entry = Entry("transient", "dead");
        await engine.SetQueueAsync(new[] { Entry("one"), entry });
        var binder = engine.NativePlayer.Source.Items[1].Source.Binder!;
        var failed = binder.Bind();
        Check(failed.Uri == null && failed.CompleteCalled && engine.CandidatesAt(1).Count == 0, "exhaustion");
        var retry = binder.Bind();
        Check(retry.Uri == Source.Url && engine.CandidatesAt(1) == entry.Candidates, "retry failed to restore candidates");
    }
    private static async Task SynchronousAutoPlay()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        engine.NativePlayer.Source.AutoAdvance = true;
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("two") });
        Check(engine.CurrentTrack == engine.Queue[0], "first event read an unpublished row");
    }

    private static async Task ReentrantReplacement()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        engine.NativePlayer.Source.AutoAdvance = true;
        Task<(int QueuedCount, string? FirstError)>? pending = null;
        void Change(object? sender, EventArgs e)
        {
            engine.CurrentTrackChanged -= Change;
            pending = engine.SetQueueAsync(new[] { Entry("replacement") });
        }
        engine.CurrentTrackChanged += Change;
        var old = await engine.SetQueueAsync(new[] { Entry("old"), Entry("stale") });
        Check(pending != null && (await pending).QueuedCount == 1, "replacement did not run");
        CheckQueue(engine, "replacement");
        Check(old.QueuedCount == 0, "replaced queue reported success");
    }
    private static async Task CurrentWinner()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("dead", "backup", "third") });
        engine.JumpTo(1);
        var args = engine.NativePlayer.Source.Items[1].Source.Binder!.Bind();
        Check(args.CompleteCalled && engine.CurrentTrack == engine.Queue[1] && engine.CurrentTrack!.Id == "backup",
            "current track retained a losing candidate");
        engine.NativePlayer.Fail();
        Check(engine.CurrentTrack == engine.Queue[1] && engine.CurrentTrack!.Id == "third" && source.Calls == 4,
            "runtime winner or retry order");
    }
    private static async Task DisposeDuringBind()
    {
        var source = new Source();
        var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("one"), Entry("blocked", "obsolete") });
        var args = engine.NativePlayer.Source.Items[1].Source.Binder!.Bind();
        engine.Dispose();
        source.Blocked.SetException(new Exception("late"));
        await args.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(args.Uri == null && source.Calls == 2, "disposed engine retried");
    }
    private static async Task ReportExhaustion()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("ok", "dead", "transient"), Entry("next") });
        engine.JumpTo(0);
        PlaybackErrorEventArgs? failure = null;
        engine.PlaybackError += (_, args) => failure = args;
        engine.NativePlayer.Fail();
        Check(failure?.Track?.Id == "ok" && failure.Failures.Count == 2 && failure.Failures[0].Error == "offline" &&
            failure.Failures[1].Error == "retry" && engine.CurrentTrack!.Id == "next", "failure report or advance");
    }
    private static async Task EagerFallback()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var start = Entry("dead", "file");
        var result = await engine.SetQueueAsync(new[] { start });
        Check(result.QueuedCount == 1 && engine.Queue.Single() == start.Candidates[1] && engine.CandidatesAt(0) == start.Candidates,
            "eager fallback");
        var insert = await engine.AppendAsync(new[] { Entry("dead", "transient"), Entry("dead", "insert") });
        Check(insert.QueuedCount == 1 && insert.FirstError == "retry" && engine.Queue[1].Id == "insert" &&
            engine.CandidatesAt(1).Count == 2, "skip failed or wrong error");
    }
    private static async Task QueueOrderAfterEdits()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var expected = Enumerable.Range(0, 80).Select(n => n.ToString()).ToList();
        await engine.SetQueueAsync(expected.Select(id => Entry(id)).ToList());
        var random = new Random(124);
        for (int step = 0; step < 300; step++)
        {
            int i = random.Next(expected.Count);
            if (step % 3 == 0)
            {
                var entry = Entry((1000 + step).ToString());
                await engine.InsertTracksAsync(i, new[] { entry });
                expected.Insert(i, entry.Primary.Id);
            }
            else if (step % 3 == 1)
            {
                Check(engine.RemoveAt(i), "remove");
                expected.RemoveAt(i);
            }
            else
            {
                int j = random.Next(expected.Count);
                if (i == j) continue;
                var id = expected[i];
                Check(engine.Move(i, j), "move");
                expected.RemoveAt(i); expected.Insert(j, id);
            }
            CheckQueue(engine, expected.ToArray());
        }
    }
    private static async Task QueueCost()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var queue = Enumerable.Range(0, 1001).Select(i => Entry(i.ToString(), "alternate")).ToArray();
        var items = engine.NativePlayer.Source.Items;
        for (int run = -1; run < 9; run++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            var result = await engine.SetQueueAsync(queue);
            long setup = GC.GetAllocatedBytesForCurrentThread() - start;
            Check(result.QueuedCount == queue.Length, "setup");
            items.Lookups = 0;
            start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 1; i <= 1000; ++i)
            {
                var args = items[i].Source.Binder!.Bind();
                Check(args.CompleteCalled && args.Uri == Source.Url && engine.Queue[i] == queue[i].Primary, "winner");
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            if (run >= 0) Console.WriteLine($"run={run} setup_bytes={setup} bind_bytes={bytes} item_lookups={items.Lookups}");
        }
        Check(source.Calls == 10010, "wrong source calls");
    }
}
