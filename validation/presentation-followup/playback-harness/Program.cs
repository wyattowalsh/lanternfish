using System;
using System.Linq;
using System.Threading.Tasks;
using Lanternfish.Core.Library;
using Lanternfish.Core.Models;
using Lanternfish.Core.Sources;
using Lanternfish.Playback;

internal static partial class Program
{
    private static TrackMergeResult Entry(params string[] ids)
    {
        var tracks = ids.Select(id => new Track { Id = id, Title = id, SourceId = "test" }).ToArray();
        return new TrackMergeResult { Primary = tracks[0], Candidates = tracks };
    }
    private static void Check(bool result, string message)
    { if (!result) throw new Exception(message); }
    private static void CheckQueue(PlaybackEngine engine, params string[] ids)
    {
        Check(engine.Queue.Select(t => t.Id).SequenceEqual(ids), "managed queue changed");
        Check(engine.NativePlayer.Source.Items.Select(item => item.Title).SequenceEqual(ids), "native list fixture diverged");
        for (int i = 0; i < ids.Length; i++) Check(engine.CandidatesAt(i)[0].Id == ids[i], "candidate mismatch");
    }
    private static async Task ReplacementDuringStart()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var old = engine.SetQueueAsync(new[] { Entry("blocked"), Entry("old") });
        await engine.SetQueueAsync(new[] { Entry("live") });
        source.Blocked.SetResult(Source.Url);
        var result = await old;
        CheckQueue(engine, "live");
        Check(result.QueuedCount == 0, "superseded queue reported success");
    }
    private static async Task ReplacementDuringInsert()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("old") });
        var insert = engine.AppendAsync(new[] { Entry("blocked"), Entry("old2") });
        await engine.SetQueueAsync(new[] { Entry("live") });
        source.Blocked.SetResult(Source.Url);
        var result = await insert;
        CheckQueue(engine, "live");
        Check(result.QueuedCount == 0 && source.Calls == 3, "obsolete insertion continued resolving");
    }
    private static async Task RemovalDuringInsert()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("a"), Entry("b") });
        var insert = engine.AppendAsync(new[] { Entry("blocked") });
        Check(engine.RemoveAt(1), "remove failed");
        source.Blocked.SetResult(Source.Url);
        Check((await insert).QueuedCount == 1, "append failed");
        CheckQueue(engine, "a", "blocked");
    }
    private static async Task DisposeDuringStart()
    {
        var source = new Source();
        var engine = new PlaybackEngine(new[] { source });
        var start = engine.SetQueueAsync(new[] { Entry("blocked") });
        engine.Dispose();
        source.Blocked.SetResult(Source.Url);
        Check((await start).QueuedCount == 0 && engine.Queue.Count == 0, "published after dispose");
    }
    private static async Task BindAndFailOver()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var result = await engine.SetQueueAsync(new[] { Entry("file"), Entry("start"), Entry("dead", "fallback"), Entry("dead") }, 1);
        var list = engine.NativePlayer.Source;
        Check(result.QueuedCount == 4 && source.Calls == 1 && engine.CurrentTrack!.Id == "start", "eager/lazy setup");
        var file = list.Items[0].Source.Binder!.Bind();
        Check(file.CompleteCalled && file.File != null && file.Uri == null, "local binding");
        var fallback = list.Items[2].Source.Binder!.Bind();
        Check(fallback.CompleteCalled && fallback.Uri == Source.Url && engine.Queue[2].Id == "fallback" &&
            engine.CandidatesAt(2).Count == 2, "ordered fallback");
        var dead = list.Items[3].Source.Binder!.Bind();
        Check(dead.CompleteCalled && dead.Uri == null && dead.File == null && engine.CandidatesAt(3).Count == 0, "exhausted binding");
        var failed = await engine.SetQueueAsync(new[] { Entry("dead") });
        Check(failed.QueuedCount == 0 && failed.FirstError == "offline", "single-source eager error");
    }
    private static async Task RuntimeFailover()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("first", "second"), Entry("next") });
        engine.JumpTo(0);
        engine.NativePlayer.Fail();
        Check(engine.Queue[0].Id == "second" && engine.CandidatesAt(0).Count == 2, "runtime candidate swap");
    }
    private static async Task RetiredBinder()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("first"), Entry("obsolete") });
        var old = engine.NativePlayer.Source.Items[1].Source.Binder!;
        await engine.SetQueueAsync(new[] { Entry("new") });
        int calls = source.Calls;
        var args = old.Bind();
        Check(args.CompleteCalled && source.Calls == calls && args.Uri == null, "obsolete binder still contacted source");
        CheckQueue(engine, "new");
    }
    private static async Task ReplaceDuringBind()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("first"), Entry("blocked") });
        var args = engine.NativePlayer.Source.Items[1].Source.Binder!.Bind();
        Check(!args.CompleteCalled && source.Calls == 2, "binding must be pending");
        await engine.SetQueueAsync(new[] { Entry("live"), Entry("second") });
        source.Blocked.SetResult(Source.Url);
        await args.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(args.Uri == null && args.File == null, "published binding after replacement");
        CheckQueue(engine, "live", "second");
    }
    private static async Task MoveDuringBind()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("first"), Entry("dead", "blocked"), Entry("other") });
        var args = engine.NativePlayer.Source.Items[1].Source.Binder!.Bind();
        Check(engine.Move(1, 2), "move failed");
        source.Blocked.SetResult(Source.Url);
        await args.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(args.Uri == Source.Url && engine.Queue[1].Id == "other" && engine.Queue[2].Id == "blocked" &&
            engine.CandidatesAt(2)[0].Id == "dead", "resolved the pre-move slot");
    }
    private static async Task InsertNextWithAppend()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        await engine.SetQueueAsync(new[] { Entry("playing") });
        engine.JumpTo(0);
        var next = engine.InsertNextAsync(new[] { Entry("blocked") });
        await engine.AppendAsync(new[] { Entry("last") });
        source.Blocked.SetResult(Source.Url);
        await next;
        CheckQueue(engine, "playing", "blocked", "last");
    }
    private static async Task Measure()
    {
        var source = new Source();
        using var engine = new PlaybackEngine(new[] { source });
        var queue = Enumerable.Range(0, 1001).Select(i => Entry(i.ToString())).ToList();
        await engine.SetQueueAsync(queue);
        var items = engine.NativePlayer.Source.Items;
        Check(source.Calls == 1, "unexpected eager fetch");
        for (int run = -1; run < 9; run++)
        {
            items.Lookups = 0;
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 1; i <= 1000; i++)
            {
                var args = items[i].Source.Binder!.Bind();
                Check(args.Uri == Source.Url && args.CompleteCalled && engine.Queue[i] == queue[i].Primary, "binding mismatch");
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            if (run >= 0) Console.WriteLine($"run={run} allocated_bytes={bytes} item_lookups={items.Lookups}");
        }
        Check(source.Calls == 10001, "changed source resolution count");
    }
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--measure")) { await Measure(); return 0; }
        var tests = new Func<Task>[] { ReplacementDuringStart, ReplacementDuringInsert, RemovalDuringInsert,
            DisposeDuringStart, BindAndFailOver, RuntimeFailover, RetiredBinder, ReplaceDuringBind, MoveDuringBind, InsertNextWithAppend };
        if (args.Contains("--lifetime")) tests = LifetimeCases;
        if (args.Contains("--queue-cost")) { await QueueCost(); return 0; }
        int failed = 0;
        foreach (var test in tests)
        {
            try { await test(); Console.WriteLine("PASS " + test.Method.Name); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + test.Method.Name + ": " + e.Message); }
        }
        Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed");
        return failed == 0 ? 0 : 1;
    }
}
