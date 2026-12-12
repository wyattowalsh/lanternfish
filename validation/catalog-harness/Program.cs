using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lanternfish.Core.Library;
using Lanternfish.Core.Models;
using Lanternfish.Core.Sources;

internal static class Program
{
    private static Album Album(string id) => new Album { Id = id, SourceId = "fake", Artist = "Test", Title = id };
    private static LibrarySnapshot Snapshot(params Album[] albums)
        => new LibrarySnapshot { Albums = albums, GeneratedAtUtc = DateTimeOffset.UtcNow };
    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Retire(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
    }

    private static async Task LateSnapshotCannotRepopulate()
    {
        var started = Signal<bool>(); var pending = Signal<LibrarySnapshot?>();
        var store = new FakeStore { Load = _ => { started.TrySetResult(true); return pending.Task; } };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(new FakeSource());
        var load = library.EnsureLoadedAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        library.DropMemoryIndex(suspend: true);
        pending.SetResult(Snapshot(Album("obsolete")));
        await Retire(load);
        Require(!library.IsIndexResident && library.Albums.Count == 0, "Late snapshot repopulated retired catalog");
        store.Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot(Album("fresh")));
        bool notifiedReady = false;
        library.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(MusicLibrary.IsIndexResident) && library.IsIndexResident)
                notifiedReady = library.Albums.Count == 1 && library.Albums[0].Id == "fresh";
        };
        await library.OnLeavingBackgroundAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(notifiedReady, "Readiness was not emitted after current rows were published");
    }

    private static async Task EmptyRestoreStillNotifies()
    {
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot()) };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(new FakeSource());
        library.DropMemoryIndex(suspend: true);
        bool ready = false;
        library.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(MusicLibrary.IsIndexResident)) ready = library.IsIndexResident;
        };
        await library.OnLeavingBackgroundAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(ready && library.Albums.Count == 0, "Empty catalog never became ready");
    }

    private static async Task LateCrawlCannotRepublishOrSave()
    {
        var started = Signal<bool>(); var pending = Signal<IReadOnlyList<Album>>();
        var source = new FakeSource {
            Albums = (offset, limit, ct) => { started.TrySetResult(true); return pending.Task; }
        };
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot()) };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(source);
        await library.EnsureLoadedAsync();
        var refresh = library.RefreshSourceAsync(source.SourceId);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        library.DropMemoryIndex(suspend: true);
        pending.SetResult(new[] { Album("obsolete") });
        await Retire(refresh);
        Require(library.Albums.Count == 0 && store.Saves == 0, "Obsolete crawl published or persisted");
    }

    private static async Task RetiredForegroundProbeIsCanceled()
    {
        var probeStarted = Signal<CancellationToken>(); var release = Signal<bool>();
        var source = new FakeSource { Probe = token => { probeStarted.TrySetResult(token); return release.Task; } };
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot(Album("fresh"))) };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(source);
        await library.EnsureLoadedAsync();
        library.DropMemoryIndex(suspend: true);
        var restoration = library.OnLeavingBackgroundAsync();
        var token = await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        library.DropMemoryIndex(suspend: true);
        bool canceled = token.IsCancellationRequested;
        release.SetResult(true);
        await Retire(restoration);
        Require(canceled, "Foreground restoration's in-flight probe was not canceled by the next background transition");
        Require(!library.IsIndexResident && library.Albums.Count == 0, "Retired foreground restore republished catalog");
    }

    private static async Task<int> Main()
    {
        var tests = new (string name, Func<Task> test)[] {
            (nameof(LateSnapshotCannotRepopulate), LateSnapshotCannotRepopulate),
            (nameof(EmptyRestoreStillNotifies), EmptyRestoreStillNotifies),
            (nameof(LateCrawlCannotRepublishOrSave), LateCrawlCannotRepublishOrSave),
            (nameof(RetiredForegroundProbeIsCanceled), RetiredForegroundProbeIsCanceled)
        };
        int failed = 0;
        foreach (var (name, test) in tests)
        {
            try { await test(); Console.WriteLine("PASS " + name); }
            catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + ": " + ex.Message); }
        }
        Console.WriteLine($"{tests.Length-failed}/{tests.Length} headless production-source tests passed.");
        return failed == 0 ? 0 : 1;
    }
}
