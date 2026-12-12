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
    public class FakeSource : IMusicSource, IVolumeAwareSource
    {
        public string SourceId => "fake";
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
        public Task<IReadOnlyList<Track>> SearchTracksAsync(string query, CancellationToken ct = default)
            => throw new NotSupportedException();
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
