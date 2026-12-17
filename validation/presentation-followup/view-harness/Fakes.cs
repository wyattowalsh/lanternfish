using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lanternfish.Core.Library;
using Lanternfish.Core.Models;

namespace Lanternfish.Core
{
    public enum MergedCopyPreference { PreferLocal, PreferHighestQuality }
}

namespace Lanternfish.Core.Library
{
    public sealed class TrackMergeResult
    {
        public bool HasMultipleSources => Candidates.Count > 1;
        public Track Primary { get; init; } = null!;
        public IReadOnlyList<Track> Candidates { get; init; } = Array.Empty<Track>();
    }

    // Simulates track-cache resolution via the fake source; no WinRT cache is tested.
    public static class TrackListCache
    {
        public static async Task<IReadOnlyList<TrackMergeResult>> GetMergedTracksAsync(
            AlbumMergeResult result, IReadOnlyList<string> priority,
            Func<string, Sources.IMusicSource?> resolve, CancellationToken ct = default)
        {
            var tracks = await resolve(result.Primary.SourceId)!.GetAlbumTracksAsync(result.Primary.Id, ct);
            var slots = new List<TrackMergeResult>();
            foreach (var track in tracks) slots.Add(new TrackMergeResult { Primary = track, Candidates = new[] { track } });
            return slots;
        }
    }
}

namespace Lanternfish.Core.Sources
{
    public class FakeSource : IMusicSource, IVolumeAwareSource, IArtistInfoSource
    {
        public string SourceId { get; init; } = "fake";
        public string DisplayName => "Test source";
        public Func<int, int, CancellationToken, Task<IReadOnlyList<Album>>> Albums { get; set; }
            = (_, _, _) => Task.FromResult<IReadOnlyList<Album>>(Array.Empty<Album>());
        public Func<CancellationToken, Task> Probe { get; set; } = _ => Task.CompletedTask;
        public Func<string, CancellationToken, Task<IReadOnlyList<Track>>> Tracks { get; set; }
            = (_, _) => throw new NotSupportedException();
        public int ReachabilityReads;
        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<Album>> GetAlbumsAsync(int offset, int limit, CancellationToken ct = default)
            => Albums(offset, limit, ct);
        public Task<IReadOnlyList<Track>> GetAlbumTracksAsync(string albumId, CancellationToken ct = default)
            => Tracks(albumId, ct);
        public Task<IReadOnlyList<Album>> SearchAlbumsAsync(string query, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Func<string, CancellationToken, Task<IReadOnlyList<Track>>> Search { get; set; }
            = (_, _) => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());
        public Func<CancellationToken, Task<ArtistInfo?>> Info { get; set; }
            = _ => Task.FromResult<ArtistInfo?>(null);
        public Task<ArtistInfo?> GetArtistInfoAsync(string name, int cap, CancellationToken ct = default) => Info(ct);
        public Task<IReadOnlyList<Track>> SearchTracksAsync(string query, CancellationToken ct = default) => Search(query, ct);
        public Task<Uri> ResolveStreamUriAsync(Track track, CancellationToken ct = default)
            => throw new NotSupportedException();
        public StreamFormatInfo DescribeStreamFormat(Track track) => throw new NotSupportedException();
        public Task<Uri?> ResolveArtUriAsync(Track track, int maxDimension, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task ProbeVolumesAsync(CancellationToken ct = default) => Probe(ct);
        public bool IsReachable(Album album) { Interlocked.Increment(ref ReachabilityReads); return true; }
    }
    public sealed class LocalFileSource : FakeSource
    {
        internal void ReleaseIndex() { }
    }
}

internal sealed class FakeStore : ILibrarySnapshotStore
{
    public Func<CancellationToken, Task<LibrarySnapshot?>> Load { get; set; } = _ => Task.FromResult<LibrarySnapshot?>(null);
    public int Saves;
    public Task<LibrarySnapshot?> LoadAsync(string id, CancellationToken ct = default) => Load(ct);
    public Task SaveAsync(string id, IReadOnlyList<Album> albums, CancellationToken ct = default)
    { Interlocked.Increment(ref Saves); return Task.CompletedTask; }
    public Task DeleteAsync(string id) => Task.CompletedTask;
}

namespace Windows.UI
{
    public struct Color { public static Color FromArgb(byte a, byte r, byte g, byte b) => new(); }
}
namespace Windows.UI.Text
{
    public struct FontWeight { }
    public enum TextDecorations { None, Strikethrough }
    public static class FontWeights { public static FontWeight SemiBold => new(); public static FontWeight Normal => new(); }
}
namespace Windows.UI.Xaml.Media
{
    public class Brush { }
    public class SolidColorBrush : Brush { public SolidColorBrush(Color color) { } }
}
namespace Windows.UI.Xaml.Media.Imaging { public class BitmapImage { } }
namespace Windows.UI.Core
{
    public enum CoreDispatcherPriority { Normal }
    public sealed class CoreDispatcher
    {
        public int Calls;
        public SynchronizationContext? Ui;
        public bool HasThreadAccess => Ui == null || SynchronizationContext.Current == Ui;
        public Task RunAsync(CoreDispatcherPriority priority, Action action)
        {
            Calls++;
            if (HasThreadAccess) { action(); return Task.CompletedTask; }
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Ui!.Post(_ => { action(); tcs.SetResult(true); }, null);
            return tcs.Task;
        }
    }
    public class CoreWindow
    {
        public static CoreWindow GetForCurrentThread() => new();
        public CoreDispatcher Dispatcher { get; } = new();
    }
}
namespace Windows.UI.Xaml
{
    public class Application
    {
        public static Application Current { get; set; } = null!;
        public Dictionary<string, object> Resources { get; } = new()
        {
            ["TvAccentBrush"] = new Media.Brush(),
            ["TvInkMutedBrush"] = new Media.Brush()
        };
    }
    public class Window
    {
        public static Window Current { get; } = new();
        public Core.CoreDispatcher Dispatcher { get; } = new();
    }
}
namespace TrivialiVisualizerEffect
{
    public static class SampleBus { public static void SetCaptureEnabled(bool enabled) { } }
}
namespace Lanternfish
{
    public sealed class App : Windows.UI.Xaml.Application
    {
        public bool SourcesRestored => true;
        public event EventHandler? SourcesRestoredChanged { add { } remove { } }
        public Core.ArtCache ArtCache { get; } = new();
    }
}
namespace Lanternfish.Core
{
    using Windows.UI.Xaml.Media.Imaging;
    public sealed class ArtCache
    {
        public const int NowPlayingDecodeCap = 1080;
        public const int GridDecodeCap = 300;
        public int Gets;
        public Func<string, CancellationToken, Task<BitmapImage?>> Fetch = (_, _) => Task.FromResult<BitmapImage?>(new());
        public Task<BitmapImage?> GetAsync(Uri? uri, int cap, string source, string id, CancellationToken ct = default)
        { Gets++; return Fetch(id, ct); }
        public Task<BitmapImage?> TryGetCachedAsync(int cap, string source, string id, CancellationToken ct = default)
            => Fetch(id, ct);
    }
    public static class BrowseStateSettings
    {
        public static ViewModels.BrowseCategory LastCategory { get; set; }
    }
    public static class SearchHistorySettings
    {
        public const int MaxEntries = 8;
        public static int Writes;
        public static IReadOnlyList<string> Load() => Array.Empty<string>();
        public static void Save(IEnumerable<string> entries) => Writes++;
    }
}
namespace Lanternfish.Core.Library
{
    public class PersonalLibraryService
    {
        public IReadOnlyList<Personal.Playlist> Playlists => Array.Empty<Personal.Playlist>();
    }
}
namespace Lanternfish.Playback
{
    public class PlaybackEngine
    {
        public event EventHandler? CurrentTrackChanged;
        public Track? CurrentTrack { get; private set; }
        public void Set(Track? track) { CurrentTrack = track; CurrentTrackChanged?.Invoke(this, EventArgs.Empty); }
    }
}
namespace Lanternfish.ViewModels
{
    public enum LikedSortMode { RecentlyLiked, Title }
    public class MyMusicViewModel : IDisposable
    {
        public MyMusicViewModel(Core.Library.PersonalLibraryService personal, Core.Library.MusicLibrary library) { }
        public event EventHandler? ContentChanged { add { } remove { } }
        public LikedSortMode LikedSortMode => LikedSortMode.Title;
        public IReadOnlyList<string> JumpBarKeys => Array.Empty<string>();
        public IReadOnlyList<object> LikedSongs => Array.Empty<object>();
        public IReadOnlyList<object> Playlists => Array.Empty<object>();
        public void Dispose() { }
    }
}
