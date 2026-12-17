using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Lanternfish.Core;
using Lanternfish.Core.Models;
using Lanternfish.Playback;
using Lanternfish.ViewModels;

internal static partial class Program
{
    private static readonly Func<Task>[] BrowseCases =
    {
        InactiveRows, ActiveAlbums, ActiveArtists, ActiveSongs, PartialRefresh, DuplicateShrink,
        ReplacementSource, RefreshMetadata, HideDuringSongs, JumpKeys, ReopenCollapsed, BasicNavigation, RandomizedSongs, SourcesSortDeterministically
    };

    private static LibraryViewModel Browse(Fixture f)
    {
        Window.Current.Dispatcher.Ui = SynchronizationContext.Current!;
        BrowseStateSettings.LastCategory = BrowseCategory.Albums;
        return new LibraryViewModel(f.Library, engine: f.Engine);
    }

    private static async Task Songs(LibraryViewModel vm, int count)
    {
        vm.Category = BrowseCategory.Songs;
        await Until(() => !vm.IsSongsLoading);
        Require(vm.DisplayedSongs.Count == count && !vm.ShowSongsError, "song count " + vm.DisplayedSongs.Count);
    }

    private static Track Song(int i, string source = "fake", string? title = null) =>
        new Track { SourceId = source, Id = i.ToString(), Title = title ?? "Song " + i.ToString("D6") };

    private static void Populate(Fixture f, int count) =>
        f.Source.Tracks = (_, _) => Task.FromResult<IReadOnlyList<Track>>(Enumerable.Range(1, count).Select(i => Song(i)).ToArray());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] Rows(LibraryViewModel vm) =>
        vm.DisplayedSongs.Cast<object>().Concat(vm.DisplayedAlbums).Concat(vm.DisplayedArtists)
            .Select(o => new WeakReference(o)).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Alive(WeakReference[] rows)
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        return rows.Count(r => r.IsAlive);
    }

    private static async Task InactiveRows()
    {
        using var f = new Fixture(1);
        Populate(f, 20000);
        using var vm = Browse(f);
        vm.Category = BrowseCategory.Artists;
        await Songs(vm, 20000);
        var references = Rows(vm);
        Require(references.Length == 20002, "fixture incomplete");
        vm.Category = BrowseCategory.Playlists;
        f.Hide();
        int count = Alive(references);
        Console.WriteLine($"loaded_rows={references.Length} reachable_after_hide={count}");
        Require(count == 0 && vm.DisplayedSongs.Count == 0 && vm.DisplayedArtists.Count == 0 &&
            vm.DisplayedAlbums.Count == 0 && !f.Library.IsIndexResident, "collapsed projections retained rows");
        GC.KeepAlive(vm);
    }

    private static async Task ActiveAlbums()
    {
        using var f = new Fixture();
        using var vm = Browse(f);
        await Songs(vm, 3);
        vm.Category = BrowseCategory.Albums;
        var albums = vm.DisplayedAlbums;
        var tile = albums[1];
        tile.EnsureArtLoaded();
        int changes = 0;
        albums.CollectionChanged += (_, _) => changes++;
        f.Hide();
        Require(vm.DisplayedAlbums == albums && tile.ArtBitmap == null, "album replaced or artwork retained");
        await f.Restore();
        Require(changes == 0 && albums[1] == tile && tile.ArtBitmap != null && vm.DisplayedSongs.Count == 0,
            "album focus, artwork or inactive songs");
    }

    private static async Task ActiveArtists()
    {
        using var f = new Fixture();
        using var vm = Browse(f);
        vm.Category = BrowseCategory.Artists;
        var artists = vm.DisplayedArtists;
        var tile = artists.Single();
        int changes = 0;
        artists.CollectionChanged += (_, _) => changes++;
        f.Hide();
        await f.Restore();
        Require(changes == 0 && vm.DisplayedArtists == artists && artists.Single() == tile &&
            vm.DisplayedAlbums.Count == 0, "artist focus or inactive albums");
    }

    private static async Task ActiveSongs()
    {
        using var f = new Fixture();
        using var vm = Browse(f);
        await Songs(vm, 3);
        var rows = vm.DisplayedSongs;
        var first = rows[0];
        var last = rows[2];
        int events = 0;
        rows.CollectionChanged += (_, _) => events++;
        f.Hide();
        f.Engine.Set(first.Track);
        Require(!first.IsPlaying && rows.Count == 3, "hidden highlight or eviction");
        await f.Restore();
        await Until(() => !vm.IsSongsLoading);
        Require(vm.DisplayedSongs == rows && rows[0] == first && rows[2] == last &&
            first.IsPlaying && events == 0, "identical refresh disturbed song rows");
    }

    private static async Task PartialRefresh()
    {
        using var f = new Fixture();
        using var vm = Browse(f);
        await Songs(vm, 3);
        var last = vm.DisplayedSongs[2];
        var pending = Signal<IReadOnlyList<Track>>();
        var arrived = Signal<bool>();
        f.Hide();
        f.Source.Tracks = (id, _) =>
        {
            if (id != "002") return Task.FromResult(Fixture.Songs(id));
            arrived.TrySetResult(true);
            return pending.Task;
        };
        await f.Restore();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Yield();
        bool intact = vm.DisplayedSongs.Count == 3 && vm.DisplayedSongs[2] == last;
        pending.SetResult(Fixture.Songs("002"));
        await Until(() => !vm.IsSongsLoading);
        Require(intact && vm.DisplayedSongs[2] == last, "partial snapshot removed surviving row");
    }

    private static async Task DuplicateShrink()
    {
        using var f = new Fixture(1);
        var same = Song(1);
        f.Source.Tracks = (_, _) => Task.FromResult<IReadOnlyList<Track>>(new[] { same, same, Song(2) });
        using var vm = Browse(f);
        await Songs(vm, 3);
        var first = vm.DisplayedSongs[0];
        var last = vm.DisplayedSongs[2];
        Require(vm.DisplayedSongs[1] != first, "initial alias");
        f.Hide(); Populate(f, 2); await f.Restore();
        await Until(() => !vm.IsSongsLoading);
        Require(vm.DisplayedSongs.Count == 2 && vm.DisplayedSongs[0] == first && vm.DisplayedSongs[1] == last,
            "stale duplicate or lost surviving row");
    }

    private static async Task ReplacementSource()
    {
        using var f = new Fixture(1);
        f.Source.Tracks = (_, _) => Task.FromResult<IReadOnlyList<Track>>(new[] { Song(1, "a"), Song(1, "b") });
        using var vm = Browse(f);
        await Songs(vm, 2);
        var b = vm.DisplayedSongs.Single(r => r.Track.SourceId == "b");
        f.Engine.Set(b.Track);
        Require(b.IsPlaying && vm.DisplayedSongs.Count(r => r.IsPlaying) == 1, "highlight crossed sources");
        f.Hide();
        f.Source.Tracks = (_, _) => Task.FromResult<IReadOnlyList<Track>>(new[] { Song(1, "b") });
        await f.Restore();
        await Until(() => !vm.IsSongsLoading);
        Require(vm.DisplayedSongs.Single() == b, "source alias");
    }

    private static async Task RefreshMetadata()
    {
        using var f = new Fixture(1);
        Populate(f, 2);
        using var vm = Browse(f);
        await Songs(vm, 2);
        var first = vm.DisplayedSongs[0];
        var replacement = new Track { Id = "1", SourceId = "fake", Title = "Z", Artist = "B",
            Album = "C", Duration = TimeSpan.FromSeconds(90), Path = "fresh" };
        var notifications = new HashSet<string>();
        first.PropertyChanged += (_, e) => notifications.Add(e.PropertyName!);
        f.Hide();
        f.Source.Tracks = (_, _) => Task.FromResult<IReadOnlyList<Track>>(new[] { replacement, Song(2) });
        await f.Restore();
        await Until(() => !vm.IsSongsLoading);
        Require(vm.DisplayedSongs[1] == first && first.Track == replacement &&
            first.AsCandidates().Single() == replacement && first.DurationText == "1:30" &&
            new[] { "Title", "Artist", "Album", "DurationText", "Track" }.All(notifications.Contains),
            "stale metadata or stale playback target");
    }

    private static async Task HideDuringSongs()
    {
        using var f = new Fixture(1);
        var pending = Signal<IReadOnlyList<Track>>();
        var started = Signal<bool>();
        f.Source.Tracks = (_, _) => { started.TrySetResult(true); return pending.Task; };
        using var vm = Browse(f);
        vm.Category = BrowseCategory.Songs;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        vm.Category = BrowseCategory.Artists;
        f.Hide();
        pending.SetResult(Fixture.Songs("obsolete"));
        await f.Restore();
        Populate(f, 7);
        await Songs(vm, 7);
        Require(vm.DisplayedSongs.All(s => s.Track.Id != "obsolete"), "obsolete completion");
    }

    private static Task JumpKeys()
    {
        string[] titles = { "", "a", "Ab", "a\u0308s", "9", "9\u20e3", "ß", "Å", "Æ", "Я", "楽曲", "🎵", "𐐨", "𝄞", "Σ", "Z-" };
        foreach (string title in titles.Concat(Enumerable.Range(0, 128).SelectMany(c =>
            new[] { ((char)c).ToString(), (char)c + "x", (char)c + "\u0301" })))
        {
            var first = StringInfo.GetNextTextElement(title);
            bool letter = first.Length > 0 && CharUnicodeInfo.GetUnicodeCategory(first, 0) is
                UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter;
            Require(JumpBarKey.FirstLetter(title) == (letter ? first.ToUpperInvariant() : "#"), "incorrect jump key");
        }
        return Task.CompletedTask;
    }

    private static async Task ReopenCollapsed()
    {
        using var f = new Fixture();
        using var vm = Browse(f);
        vm.Category = BrowseCategory.Artists;
        await Songs(vm, 3);
        vm.Category = BrowseCategory.Playlists;
        f.Hide();
        await f.Restore();
        Require(vm.DisplayedSongs.Count + vm.DisplayedArtists.Count + vm.DisplayedAlbums.Count == 0, "hidden tabs rebuilt");
        for (int i = 0; i < 3; i++)
        {
            vm.Category = BrowseCategory.Albums;
            Require(vm.DisplayedAlbums.Count == 3, "albums lost");
            vm.Category = BrowseCategory.Artists;
            Require(vm.DisplayedArtists.Count == 1, "artists lost");
            await Songs(vm, 3);
            vm.Category = BrowseCategory.LikedSongs;
            f.Hide(); await f.Restore();
        }
    }

    private static async Task BasicNavigation()
    {
        using var f = new Fixture(1);
        Populate(f, 200);
        using var vm = Browse(f);
        await Songs(vm, 200);
        Require(vm.ShowJumpBar && vm.JumpBarEntries.Single(k => k.Letter == "S").FirstIndex == 0, "jump bar");
        var songs = vm.DisplayedSongs;
        int resets = 0;
        songs.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
        vm.Category = BrowseCategory.Artists;
        await Songs(vm, 200);
        Require(vm.DisplayedSongs == songs && resets == 0, "ordinary tab navigation lost rows");
    }

    private static async Task RandomizedSongs()
    {
        using var f = new Fixture(1);
        var random = new Random(221);
        Track[] NextSongs() => Enumerable.Range(0, random.Next(20, 60))
            .Select(i => Song(random.Next(10), "fake", "Song " + i.ToString("D2"))).ToArray();
        var tracks = NextSongs();
        f.Source.Tracks = (_, _) => Task.FromResult<IReadOnlyList<Track>>(tracks);
        using var vm = Browse(f);
        await Songs(vm, tracks.Length);
        var rows = vm.DisplayedSongs;
        int resets = 0;
        rows.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
        for (int trial = 0; trial < 24; trial++)
        {
            var byId = rows.GroupBy(r => r.Track.Id).ToDictionary(g => g.Key, g => new Queue<SearchTrackRowViewModel>(g));
            f.Hide();
            tracks = NextSongs();
            await f.Restore();
            await Until(() => !vm.IsSongsLoading);
            Require(vm.DisplayedSongs == rows && rows.Count == tracks.Length && rows.Distinct().Count() == tracks.Length &&
                rows.Select(r => r.Track).SequenceEqual(tracks) && resets == 0, "stale order or appearance count");
            foreach (var row in rows)
                if (byId.TryGetValue(row.Track.Id, out var previous) && previous.Count != 0)
                    Require(previous.Dequeue() == row, "surviving occurrence lost identity");
        }
    }

    private static async Task SourcesSortDeterministically()
    {
        using var f = new Fixture(1);
        f.Source.Tracks = (_, _) => Task.FromResult<IReadOnlyList<Track>>(new[] { Song(3, "b"), Song(3, "a") });
        using var vm = Browse(f);
        await Songs(vm, 2);
        Require(vm.DisplayedSongs.Select(s => s.Track.SourceId).SequenceEqual(new[] { "a", "b" }), "ambiguous source order");
    }

    private static async Task<int> BrowseCost()
    {
        using var f = new Fixture(1);
        Populate(f, 20000);
        using var vm = Browse(f);
        await Songs(vm, 20000);
        var first = vm.DisplayedSongs[0];
        int changes = 0;
        vm.DisplayedSongs.CollectionChanged += (_, _) => changes++;
        for (int i = -1; i < 9; i++)
        {
            vm.Category = BrowseCategory.Albums;
            long start = GC.GetAllocatedBytesForCurrentThread();
            vm.Category = BrowseCategory.Songs;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Require(!vm.IsSongsLoading && vm.DisplayedSongs.Count == 20000 && first == vm.DisplayedSongs[0] &&
                changes == 0 && vm.JumpBarEntries.Single(k => k.Letter == "S").FirstIndex == 0, "cached navigation");
            if (i >= 0) Console.WriteLine($"run={i} rows=20000 allocated_bytes={bytes} mutations={changes}");
        }
        return 0;
    }
}
