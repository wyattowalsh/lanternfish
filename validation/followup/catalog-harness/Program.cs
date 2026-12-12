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

    private static Track Song(string id) => new Track { Id = id, SourceId = "fake", Title = id };

    private static async Task InvalidatedSongsBuildDrainsBeforeReplacement()
    {
        var started = Signal<CancellationToken>();
        var release = Signal<IReadOnlyList<Track>>();
        int calls = 0, active = 0, peak = 0;
        var source = new FakeSource {
            Tracks = async (_, token) => {
                int inFlight = Interlocked.Increment(ref active);
                int observed;
                do { observed = Volatile.Read(ref peak); }
                while (inFlight > observed && Interlocked.CompareExchange(ref peak, inFlight, observed) != observed);
                try {
                    if (Interlocked.Increment(ref calls) == 1) {
                        started.TrySetResult(token);
                        // Model a WinRT operation that does not stop instantly when canceled.
                        return await release.Task;
                    }
                    return new[] { Song("fresh") };
                }
                finally { Interlocked.Decrement(ref active); }
            }
        };
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot(Album("album"))) };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(source);
        await library.EnsureLoadedAsync();
        var first = library.LoadAllSongsAsync(null);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        library.MergeDuplicates = false;
        bool canceled = token.IsCancellationRequested;
        var second = library.LoadAllSongsAsync(null);
        library.MergeDuplicates = true;
        var third = library.LoadAllSongsAsync(null);
        release.TrySetResult(new[] { Song("obsolete") });
        var results = await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));
        Require(canceled, "Invalidating the catalog did not cancel the outstanding Songs resolve");
        Require(peak == 1, "More than one Songs build performed I/O at once");
        Require(calls == 2, "Superseded requests did not coalesce onto one replacement build");
        Require(results.All(r => r.Count == 1 && r[0].Id == "fresh"), "A caller received stale Songs data");
    }

    private static async Task BackgroundRoundTripDoesNotRestartRetiredCaller()
    {
        var started = Signal<CancellationToken>();
        var release = Signal<IReadOnlyList<Track>>();
        int calls = 0;
        var source = new FakeSource {
            Tracks = async (_, token) => {
                if (Interlocked.Increment(ref calls) == 1) {
                    started.TrySetResult(token);
                    return await release.Task;
                }
                return new[] { Song("fresh") };
            }
        };
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot(Album("album"))) };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(source);
        await library.EnsureLoadedAsync();
        var old = library.LoadAllSongsAsync(null);
        var oldToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        library.DropMemoryIndex(suspend: true);
        Require(oldToken.IsCancellationRequested, "Backgrounding did not cancel the Songs owner");
        await library.OnLeavingBackgroundAsync();
        var current = library.LoadAllSongsAsync(null);
        release.SetResult(new[] { Song("obsolete") });
        bool oldCanceled = false;
        try { await old.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { oldCanceled = true; }
        Require(oldCanceled, "Old residency caller survived a background/foreground round trip");
        var result = await current.WaitAsync(TimeSpan.FromSeconds(5));
        Require(result.Count == 1 && result[0].Id == "fresh" && calls == 2, "New residency did not get fresh Songs");
    }

    private static async Task CancelingOriginalCallerDoesNotPoisonJoiningCaller()
    {
        var started = Signal<CancellationToken>();
        var release = Signal<IReadOnlyList<Track>>();
        int calls = 0;
        var source = new FakeSource {
            Tracks = async (_, token) => {
                if (Interlocked.Increment(ref calls) == 1) {
                    started.TrySetResult(token);
                    return await release.Task;
                }
                return new[] { Song("fresh") };
            }
        };
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot(Album("album"))) };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(source);
        await library.EnsureLoadedAsync();
        using var cancel = new CancellationTokenSource();
        var first = library.LoadAllSongsAsync(null, cancel.Token);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = library.LoadAllSongsAsync(null);
        cancel.Cancel();
        Require(token.IsCancellationRequested, "Original caller failed to cancel its build");
        release.SetResult(new[] { Song("obsolete") });
        bool firstCanceled = false;
        try { await first.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { firstCanceled = true; }
        Require(firstCanceled, "Original canceled caller received a result");
        var result = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Require(result.Count == 1 && result[0].Id == "fresh" && calls == 2, "A joined live caller got a canceled or obsolete build");
    }

    private static async Task CanceledJoinerReturnsBeforeUninterruptibleResolve()
    {
        var started = Signal<bool>();
        var release = Signal<IReadOnlyList<Track>>();
        var source = new FakeSource {
            Tracks = (_, token) => { started.TrySetResult(true); return release.Task; }
        };
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(Snapshot(Album("album"))) };
        using var library = new MusicLibrary(new ImmediateUiScheduler(), store);
        await library.AddSourceAsync(source);
        await library.EnsureLoadedAsync();
        var first = library.LoadAllSongsAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var second = library.LoadAllSongsAsync(null, cancel.Token);
        cancel.Cancel();
        bool canceled = false;
        try { await second.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (OperationCanceledException) { canceled = true; }
        catch (TimeoutException) { }
        finally { release.TrySetResult(new[] { Song("fresh") }); }
        Require(canceled, "Canceled joining caller waited for uninterruptible I/O");
        var result = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Require(result.Count == 1 && result[0].Id == "fresh", "Canceling joiner poisoned the active owner");
    }

    private static async Task<int> Main()
    {
        var tests = new (string name, Func<Task> test)[] {
            (nameof(LateSnapshotCannotRepopulate), LateSnapshotCannotRepopulate),
            (nameof(EmptyRestoreStillNotifies), EmptyRestoreStillNotifies),
            (nameof(LateCrawlCannotRepublishOrSave), LateCrawlCannotRepublishOrSave),
            (nameof(RetiredForegroundProbeIsCanceled), RetiredForegroundProbeIsCanceled),
            (nameof(InvalidatedSongsBuildDrainsBeforeReplacement), InvalidatedSongsBuildDrainsBeforeReplacement),
            (nameof(BackgroundRoundTripDoesNotRestartRetiredCaller), BackgroundRoundTripDoesNotRestartRetiredCaller),
            (nameof(CancelingOriginalCallerDoesNotPoisonJoiningCaller), CancelingOriginalCallerDoesNotPoisonJoiningCaller),
            (nameof(CanceledJoinerReturnsBeforeUninterruptibleResolve), CanceledJoinerReturnsBeforeUninterruptibleResolve)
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
