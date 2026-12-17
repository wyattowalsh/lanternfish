using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media.Imaging;
using Lanternfish;
using Lanternfish.Core;
using Lanternfish.Core.Library;
using Lanternfish.Core.Models;
using Lanternfish.Core.Sources;
using Lanternfish.Playback;
using Lanternfish.ViewModels;

// A single-thread pump preserves UI continuation ordering without claiming to emulate XAML.
// Sources deliberately ignore cancellation until their test releases them.
internal sealed class Pump : SynchronizationContext
{
    private readonly BlockingCollection<Action> _queue = new();
    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));
    public int Run(Func<Task<int>> tests)
    {
        SetSynchronizationContext(this);
        var task = tests();
        while (!task.IsCompleted)
        {
            if (!_queue.TryTake(out var action, 7000)) throw new TimeoutException("Pump stalled");
            action();
        }
        return task.GetAwaiter().GetResult();
    }
}

internal sealed class Fixture : IDisposable
{
    public readonly App App = new();
    public readonly FakeSource Source = new();
    public readonly MusicLibrary Library;
    public readonly Album[] Albums;
    public readonly ArtistSummary Artist;
    public readonly PlaybackEngine Engine = new();
    public Fixture(int count = 3, Album[]? albums = null)
    {
        AppForegroundState.Set(true);
        Application.Current = App;
        SearchHistorySettings.Writes = 0;
        Albums = albums ?? Enumerable.Range(1, count).Select(i => new Album
        {
            Id = i.ToString("D3"), SourceId = "fake", Artist = "Artist", Title = "Album " + i.ToString("D3"),
            ArtUri = new Uri("https://example.invalid/cover")
        }).ToArray();
        Artist = new ArtistSummary("artist", "Artist", Albums, new[] { "fake" });
        Source.Tracks = (id, _) => Task.FromResult(Songs(id));
        Source.Info = _ => Task.FromResult<ArtistInfo?>(new ArtistInfo("Artist", "Bio", new Uri("https://example.invalid/photo")));
        var store = new FakeStore { Load = _ => Task.FromResult<LibrarySnapshot?>(new LibrarySnapshot
            { Albums = Albums, GeneratedAtUtc = DateTimeOffset.UtcNow }) };
        Library = new MusicLibrary(new ImmediateUiScheduler(), store);
        Library.AddSourceAsync(Source).GetAwaiter().GetResult();
        Library.EnsureLoadedAsync().GetAwaiter().GetResult();
    }
    public static IReadOnlyList<Track> Songs(string id) => new[] { new Track { Id = id, Title = "Song " + id, SourceId = "fake" } };
    public void Hide() { AppForegroundState.Set(false); Library.DropMemoryIndex(suspend: true); }
    public Task Restore() { AppForegroundState.Set(true); return Library.OnLeavingBackgroundAsync(); }
    public void Dispose() { Library.Dispose(); AppForegroundState.Set(true); }
}

internal static partial class Program
{
    private static void Require(bool ok, string message)
    { if (!ok) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(3500);
        while (!ready()) await Task.Delay(10, limit.Token);
    }
    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task ArtistArt()
    {
        using var f = new Fixture();
        int bios = 0;
        f.Source.Info = _ => { bios++; return Task.FromResult<ArtistInfo?>(new ArtistInfo("Artist", "Bio", new Uri("https://example.invalid/photo"))); };
        using var vm = new ArtistAlbumsViewModel(f.Library, f.Artist);
        await Task.WhenAll(vm.LoadArtAsync(), vm.LoadArtistInfoAsync());
        var tile = vm.Albums[0];
        tile.EnsureArtLoaded();
        Require(vm.ArtBitmap != null && tile.ArtBitmap != null && vm.ArtistPhoto != null, "missing initial art");
        f.Hide();
        Require(vm.ArtBitmap == null && vm.ArtistPhoto == null && tile.ArtBitmap == null, "artist still owns decoded art");
        vm.Albums[1].EnsureArtLoaded();
        vm.Albums[1].ReleaseArt();
        await f.Restore();
        Require(vm.ArtBitmap != null && vm.ArtistPhoto != null && tile.ArtBitmap != null, "art did not resume");
        Require(vm.Albums[0] == tile && vm.Albums[1].ArtBitmap == null && bios == 1 && f.App.ArtCache.Gets == 6,
            "refetched metadata, recycled tile, or changed row identity");
    }

    private static async Task ArtistScan()
    {
        using var f = new Fixture(64);
        var blocked = Signal<IReadOnlyList<Track>>();
        var calls = new List<string>();
        CancellationToken token = default;
        f.Source.Tracks = (id, ct) =>
        {
            calls.Add(id);
            if (calls.Count == 2) { token = ct; return blocked.Task; }
            return Task.FromResult(Fixture.Songs(id));
        };
        using var vm = new ArtistAlbumsViewModel(f.Library, f.Artist);
        vm.Subcategory = ArtistSubcategory.Tracks;
        var first = vm.Tracks.Single();
        f.Hide();
        blocked.SetResult(Fixture.Songs("stale"));
        await Task.Delay(65);
        Console.WriteLine($"  hidden artist scan: additional source calls={calls.Count - 2}, added rows={vm.Tracks.Count - 1}");
        Require(token.IsCancellationRequested && vm.Tracks.Count == 1 && calls.Count == 2, "scan crossed background boundary");
        AppForegroundState.Set(true);
        Require(calls.Count == 2, "resumed before catalog");
        await f.Library.OnLeavingBackgroundAsync();
        await Until(() => !vm.IsTracksLoading);
        Require(calls.Count == 65 && vm.Tracks.First() == first && vm.Tracks.Select(x => x.Primary.Id).SequenceEqual(f.Albums.Select(a => a.Id)),
            "lost/repeated rows or restarted whole scan");
        f.Hide(); await f.Restore();
        Require(calls.Count == 65, "completed scan replayed");
    }

    private static async Task ArtistDisposed()
    {
        using var f = new Fixture();
        var wait = Signal<IReadOnlyList<Track>>();
        var photo = Signal<ArtistInfo?>();
        CancellationToken infoToken = default;
        int calls = 0;
        f.Source.Tracks = (_, _) => { calls++; return wait.Task; };
        f.Source.Info = ct => { infoToken = ct; return photo.Task; };
        var vm = new ArtistAlbumsViewModel(f.Library, f.Artist);
        var info = vm.LoadArtistInfoAsync();
        vm.Subcategory = ArtistSubcategory.Tracks;
        vm.Dispose();
        vm.Dispose();
        wait.SetResult(Fixture.Songs("stale"));
        photo.SetResult(new ArtistInfo("Artist", "Stale", new Uri("https://example.invalid/stale")));
        await info;
        await Task.Delay(35);
        f.Hide(); await f.Restore();
        Require(infoToken.IsCancellationRequested && vm.Tracks.Count == 0 && !vm.HasArtistInfo && calls == 1 && f.App.ArtCache.Gets == 0,
            "disposed page accepted metadata, art or tracks");
    }

    private static async Task AlbumLateCompletion()
    {
        using var f = new Fixture();
        var old = Signal<IReadOnlyList<Track>>();
        var art = Signal<BitmapImage?>();
        CancellationToken token = default;
        int calls = 0;
        f.Source.Tracks = (id, ct) => { if (++calls == 1) { token = ct; return old.Task; } return Task.FromResult(Fixture.Songs(id)); };
        var current = new BitmapImage();
        int loads = 0;
        f.App.ArtCache.Fetch = (_, _) => ++loads == 1 ? art.Task : Task.FromResult<BitmapImage?>(current);
        using var vm = new AlbumViewModel(f.Library, f.Albums[0], f.Engine);
        f.Hide(); await f.Restore();
        art.SetResult(new BitmapImage());
        old.SetException(new InvalidOperationException("obsolete"));
        await Task.Delay(50);
        Require(token.IsCancellationRequested && vm.ArtBitmap == current && calls == 2 && vm.Tracks.Count == 1 &&
            vm.SourcePills.Count == 1 && vm.ErrorText == null && !vm.IsLoading, "obsolete work overwrote resumed album");
    }

    private static async Task AlbumHighlight()
    {
        using var f = new Fixture();
        int calls = 0;
        f.Source.Tracks = (id, _) => { calls++; return Task.FromResult(Fixture.Songs(id)); };
        using var vm = new AlbumViewModel(f.Library, f.Albums[0], f.Engine);
        var row = vm.Tracks.Single();
        f.Hide();
        int dispatches = Window.Current.Dispatcher.Calls;
        f.Engine.Set(row.Primary);
        Require(vm.ArtBitmap == null && !row.IsPlaying && Window.Current.Dispatcher.Calls == dispatches, "hidden album retained art or processed playback event");
        await f.Restore();
        Require(vm.Tracks.Single() == row && row.IsPlaying && calls == 1 && vm.ArtBitmap != null, "album resume lost focus target or highlight");
        vm.Dispose();
        f.Engine.Set(null);
        f.Hide(); await f.Restore();
        Require(vm.ArtBitmap == null && row.IsPlaying && calls == 1, "disposed album resumed");
    }

    private static async Task SearchFast()
    {
        using var f = new Fixture();
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Album");
        await Until(() => vm.Sections.Count > 0);
        await Task.Delay(350);
        Require(!vm.ShowSpinner && !vm.IsStale && SearchHistorySettings.Writes == 1, "spinner reappeared after fast results");
    }

    private static async Task SearchDebounce()
    {
        using var f = new Fixture();
        int calls = 0;
        f.Source.Search = (_, _) => { calls++; return Task.FromResult(Fixture.Songs("001")); };
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Song");
        f.Hide();
        await Task.Delay(450);
        Require(calls == 0 && vm.Sections.Count == 0 && SearchHistorySettings.Writes == 0, "debounce launched hidden work");
        AppForegroundState.Set(true);
        await Task.Delay(410);
        Require(calls == 0, "search ran before catalog was ready");
        await f.Library.OnLeavingBackgroundAsync();
        await Until(() => vm.Sections.Count > 0);
        Require(calls == 1 && SearchHistorySettings.Writes == 1, "interrupted search did not resume exactly once");
    }

    private static async Task SearchInFlight()
    {
        using var f = new Fixture();
        var old = Signal<IReadOnlyList<Track>>();
        int calls = 0;
        CancellationToken token = default;
        f.Source.Search = (_, ct) => { if (++calls == 1) { token = ct; return old.Task; } return Task.FromResult(Fixture.Songs("002")); };
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Song");
        await Until(() => vm.ShowSpinner);
        f.Hide();
        old.SetResult(Fixture.Songs("001"));
        await Task.Delay(60);
        Require(token.IsCancellationRequested && !vm.ShowSpinner && vm.Sections.Count == 0, "hidden search published");
        await f.Restore();
        await Until(() => vm.Sections.Count > 0);
        Require(((SearchTrackRowViewModel)vm.Sections.Single().Items.Single()).Track.Id == "002" && calls == 2 && SearchHistorySettings.Writes == 1,
            "wrong search result after resume");
    }

    private static async Task SearchRetain()
    {
        using var f = new Fixture(14);
        int calls = 0;
        f.Source.Search = (_, _) => { calls++; return Task.FromResult(Fixture.Songs("001")); };
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Album");
        await Until(() => vm.Sections.Count > 0);
        var section = vm.Sections.Single();
        section.IsExpanded = true;
        var tile = (ShelfTileViewModel)section.Items.Last();
        tile.EnsureArtLoaded();
        Require(tile.ArtBitmap != null, "missing search fixture art");
        f.Hide();
        Require(tile.ArtBitmap == null, "hidden search retained art");
        await f.Restore();
        await Task.Delay(450);
        Require(vm.Sections.Single() == section && section.IsExpanded && section.Items.Last() == tile && tile.ArtBitmap != null &&
            f.App.ArtCache.Gets == 2 && calls == 1 && SearchHistorySettings.Writes == 1, "completed search rebuilt or lost expansion");
    }

    private static async Task SearchLateOnly()
    {
        using var f = new Fixture();
        var late = Signal<IReadOnlyList<Track>>();
        f.Source.Search = (_, _) => late.Task;
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Song");
        await Until(() => SearchHistorySettings.Writes > 0);
        late.SetResult(Fixture.Songs("001"));
        await Task.Delay(65);
        Require(!vm.ShowNoResults && !vm.ShowSpinner && vm.Sections.Count == 1 && vm.Sections.Single().Items.Count == 1,
            "first slow source's only match was discarded");
    }

    private static async Task SearchResumeLateSource()
    {
        using var f = new Fixture();
        var late = Signal<IReadOnlyList<Track>>();
        int fastCalls = 0, slowCalls = 0;
        CancellationToken token = default;
        f.Source.Search = (_, _) => { fastCalls++; return Task.FromResult(Fixture.Songs("001")); };
        var slow = new FakeSource { SourceId = "slow" };
        slow.Search = (_, ct) => { if (++slowCalls == 1) { token = ct; return late.Task; } return Task.FromResult(Fixture.Songs("002")); };
        await f.Library.AddSourceAsync(slow);
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Song");
        await Until(() => vm.Sections.Count > 0);
        var section = vm.Sections.Single();
        var first = section.Items.Single();
        f.Hide();
        await f.Restore();
        late.SetResult(Fixture.Songs("stale"));
        await Task.Delay(80);
        Require(token.IsCancellationRequested && fastCalls == 1 && slowCalls == 2 && SearchHistorySettings.Writes == 1 &&
            vm.Sections.Single() == section && section.Items.First() == first &&
            section.Items.Cast<SearchTrackRowViewModel>().Select(x => x.Track.Id).SequenceEqual(new[] { "001", "002" }),
            "lost outstanding source, replayed completed search or accepted retired result");
    }

    private static async Task SearchSourceTimeout()
    {
        using var f = new Fixture();
        f.Source.Search = (_, _) => Task.FromCanceled<IReadOnlyList<Track>>(new CancellationToken(true));
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Album");
        await Task.Delay(700);
        Require(!vm.ShowSpinner && vm.Sections.Any(s => s.ShowShelf) && vm.Sections.Any(s => s.HasError),
            "source timeout discarded local results");
    }

    private static async Task SearchAliasGrouping()
    {
        var albums = new[]
        {
            new Album { SourceId = "fake", Artist = "The ÁBC", Title = "First", Id = "a" },
            new Album { SourceId = "fake", Artist = "ABC", Title = "Second", Id = "b" },
            new Album { SourceId = "fake", Artist = "The ÁBC", Title = "Third", Id = "c" },
            new Album { SourceId = "fake", Artist = "XYZ", Title = "Fourth", Id = "d" }
        };
        using var f = new Fixture(albums: albums);
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        var group = ArtistGrouping.BuildAll(f.Library.Albums)["abc"];
        Require(group.Albums.Count == 3, "fixture lost an alias");
        vm.OnQueryChanged(group.Name);
        await Until(() => SearchHistorySettings.Writes == 1);
        var hit = ((ShelfTileViewModel)vm.Sections.Single(s => s.Header == "Artists").Items.Single()).Artist!;
        Require(hit.Name == group.Name && hit.Albums.SequenceEqual(group.Albums) && hit.SourceIds.SequenceEqual(group.SourceIds),
            "filtered search changed artist membership");
        vm.OnQueryChanged(group.Name == "ABC" ? "The ÁBC" : "ABC");
        await Until(() => SearchHistorySettings.Writes == 2);
        Require(!vm.Sections.Any(s => s.Header == "Artists"), "non-display alias overrode first name");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ArtistInfoRequest Request, WeakReference Cover, WeakReference Photo) Navigate(Fixture f)
    {
        using var vm = new ArtistAlbumsViewModel(f.Library, f.Artist);
        vm.LoadArtAsync().GetAwaiter().GetResult();
        vm.LoadArtistInfoAsync().GetAwaiter().GetResult();
#if PREVIOUS_PAYLOAD
        var request = new ArtistInfoRequest(vm.ArtistName, vm.Monogram, vm.FactsText, vm.BiographyText, vm.GenresText, vm.ArtBitmap, vm.ArtistPhoto);
#else
        var request = new ArtistInfoRequest(vm);
        Require(request.Cover!.ReadAsync(f.App.ArtCache, default).Result == vm.ArtBitmap &&
                request.Photo!.ReadAsync(f.App.ArtCache, default).Result == vm.ArtistPhoto, "navigation failed to reuse live images");
#endif
        return (request, new WeakReference(vm.ArtBitmap), new WeakReference(vm.ArtistPhoto));
    }

    private static Task ArtistNavigationOwnership()
    {
        using var f = new Fixture();
        var (request, cover, photo) = Navigate(f);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Require(!cover.IsAlive && !photo.IsAlive, "navigation history pins decoded bitmaps");
        Require(request.BiographyText == "Bio", "lost request text");
#if !PREVIOUS_PAYLOAD
        var keys = new List<string>();
        f.App.ArtCache.Fetch = (id, _) => { keys.Add(id); return Task.FromResult<BitmapImage?>(null); };
        Require(request.Cover!.ReadAsync(f.App.ArtCache, default).Result == null && request.Photo!.ReadAsync(f.App.ArtCache, default).Result == null
            && keys.SequenceEqual(new[] { "001", "artist:artist" }) && f.App.ArtCache.Gets == 2, "cache-only fallback changed identity or fetched");
#endif
        GC.KeepAlive(request);
        return Task.CompletedTask;
    }

    // Measures the actual query path including the debounce and render, on the pump
    // thread only. No fixture creation or remote I/O. One warmup, then fresh queries.
    private static async Task<int> Measure()
    {
        var albums = Enumerable.Range(0, 20000).Select(i => new Album
        {
            Id = i.ToString(), Artist = "Artist " + (i % 2000).ToString("D4"), Title = "Album " + i, SourceId = "fake"
        }).ToArray();
        using var f = new Fixture(albums: albums);
        Require(f.Library.Albums.Count == 20000, "bad catalog size");
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        for (int i = -1; i < 9; i++)
        {
            var done = Signal<bool>();
            void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            { if (args.PropertyName == nameof(vm.HasRecentQueries)) done.TrySetResult(true); }
            vm.PropertyChanged += Changed;
            long before = GC.GetAllocatedBytesForCurrentThread();
            vm.OnQueryChanged("Artist " + (1200 + i));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            vm.PropertyChanged -= Changed;
            Require(vm.Sections.Count == 2 && vm.Sections.Single(s => s.Header == "Artists").AllItems.Count == 1 &&
                vm.Sections.Single(s => s.Header == "Albums").AllItems.Count == 10, "result mismatch");
            if (i >= 0) Console.WriteLine($"query={i} allocated_bytes={bytes}");
        }
        return 0;
    }

    private static async Task ThrowingCancellationDuringHide()
    {
        using var f = new Fixture();
        var pending = Signal<IReadOnlyList<Album>>();
        bool callback = false;
        f.Source.Albums = (_, _, ct) =>
        {
            ct.Register(() => { callback = true; throw new InvalidOperationException("fault injection"); });
            return pending.Task;
        };
        var crawl = f.Library.RefreshSourceAsync("fake");
        try
        {
            f.Hide();
            Require(callback && !f.Library.IsIndexResident && f.Library.Albums.Count == 0,
                "faulting callback prevented the catalog from dropping");
        }
        finally
        {
            pending.TrySetResult(f.Albums);
            await crawl.WaitAsync(TimeSpan.FromSeconds(2));
        }
        await f.Restore();
        Require(f.Library.IsIndexResident && f.Library.Albums.Count == 3, "restore failed after cancellation fault");
    }

    private static async Task CrawlCancellationReentry()
    {
        using var f = new Fixture();
        var pending = Signal<IReadOnlyList<Album>>();
        bool entered = false;
        f.Source.Albums = (_, _, ct) =>
        {
            ct.Register(() =>
            {
                // A worker must be able to access the registry during cancellation.
                var work = Task.Factory.StartNew(() => f.Library.TryGetSource("fake"), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                entered = work.Wait(TimeSpan.FromSeconds(1)) && work.Result == f.Source;
            });
            return pending.Task;
        };
        var crawl = f.Library.RefreshSourceAsync("fake");
        f.Hide();
        pending.SetResult(f.Albums);
        await crawl.WaitAsync(TimeSpan.FromSeconds(2));
        Require(entered && f.Library.Albums.Count == 0, "source cancellation ran under catalog lock");
    }

    private static async Task OverlappingArtistGenerations()
    {
        using var f = new Fixture();
        var first = Signal<IReadOnlyList<Track>>();
        var second = Signal<IReadOnlyList<Track>>();
        var discarded = Signal<ArtistInfo?>();
        int calls = 0, infoCalls = 0;
        f.Source.Tracks = (id, _) => ++calls switch { 1 => first.Task, 2 => second.Task, _ => Task.FromResult(Fixture.Songs(id)) };
        f.Source.Info = _ => ++infoCalls == 1 ? discarded.Task : Task.FromResult<ArtistInfo?>(new ArtistInfo("Artist", "Current"));
        using var vm = new ArtistAlbumsViewModel(f.Library, f.Artist);
        var staleInfo = vm.LoadArtistInfoAsync();
        vm.Subcategory = ArtistSubcategory.Tracks;
        f.Hide();
        await f.Restore();
        first.SetResult(Fixture.Songs("stale"));
        discarded.SetResult(new ArtistInfo("Artist", "Stale"));
        await staleInfo;
        await Task.Delay(50);
        Require(vm.IsTracksLoading && vm.Tracks.Count == 0 && vm.BiographyText == "Current",
            "retired completion overwrote the replacement generation");
        second.SetResult(Fixture.Songs("001"));
        await Until(() => !vm.IsTracksLoading);
        Require(calls == 4 && vm.Tracks.Select(t => t.Primary.Id).SequenceEqual(f.Albums.Select(a => a.Id)), "artist cursor corrupted");
    }

    private static async Task SupersededSearch()
    {
        using var f = new Fixture();
        var pending = Signal<IReadOnlyList<Track>>();
        int calls = 0;
        CancellationToken token = default;
        f.Source.Search = (_, ct) => { if (++calls == 1) { token = ct; return pending.Task; } return Task.FromResult(Fixture.Songs("002")); };
        using var vm = new SearchViewModel(f.Library, new PersonalLibraryService());
        vm.OnQueryChanged("Song");
        await Until(() => vm.ShowSpinner);
        vm.OnQueryChanged("002");
        pending.SetResult(Fixture.Songs("001"));
        await Until(() => SearchHistorySettings.Writes == 1);
        Require(token.IsCancellationRequested && vm.RecentQueries.Single() == "002" &&
            vm.Sections.SelectMany(s => s.Items).OfType<SearchTrackRowViewModel>().Single().Track.Id == "002",
            "superseded query changed results");
        vm.OnQueryChanged("");
        f.Hide(); await f.Restore();
        await Task.Delay(400);
        Require(vm.Sections.Count == 0 && vm.HeroItem == null && vm.ShowEmptyPrompt && !vm.ShowSpinner && calls == 2, "empty query resumed");
    }

    private static async Task<int> Run(bool browse)
    {
        var cases = new Func<Task>[] { ArtistArt, ArtistScan, ArtistDisposed, AlbumLateCompletion, AlbumHighlight,
            SearchFast, SearchDebounce, SearchInFlight, SearchRetain, SearchLateOnly, SearchResumeLateSource,
            SearchSourceTimeout, SearchAliasGrouping, ArtistNavigationOwnership, OverlappingArtistGenerations,
            SupersededSearch, ThrowingCancellationDuringHide, CrawlCancellationReentry };
        if (browse) cases = BrowseCases;
        int failed = 0;
        foreach (var test in cases)
        {
            try { await test(); Console.WriteLine("PASS " + test.Method.Name); }
            catch (Exception ex) { failed++; Console.WriteLine("FAIL " + test.Method.Name + ": " + ex.Message); }
        }
        Console.WriteLine($"{cases.Length - failed}/{cases.Length} passed");
        return failed == 0 ? 0 : 1;
    }

    public static int Main(string[] args) => new Pump().Run(args.Contains("--measure") ? Measure : args.Contains("--browse-cost") ? BrowseCost : () => Run(args.Contains("--browse")));
}
