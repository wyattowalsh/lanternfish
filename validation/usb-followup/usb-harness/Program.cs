using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lanternfish.Core;
using Lanternfish.Core.Models;
using Lanternfish.Core.Sources;
using Lanternfish.Playback;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.FileProperties;

static class Program
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static StorageFolder Drive(int count, int tracksPerAlbum)
    {
        AppForegroundState.IsForeground = true;
        StorageApplicationPermissions.FutureAccessList = new();
        var root = new StorageFolder();
        var drive = new StorageFolder();
        root.Folders.Add(drive);
        KnownFolders.RemovableDevices = root;
        for (int i = 0; i < count; i++)
        {
            var file = new StorageFile { Path = $"/usb/{i}.flac" };
            var tags = file.Properties.Music;
            tags.RawAlbum = "Album " + (i / tracksPerAlbum);
            tags.RawTitle = i == 0 ? "" : "Track " + i;
            tags.TrackNumber = (uint)(i % tracksPerAlbum) + 1;
            drive.Files.Add(file);
        }
        return drive;
    }
    private static async Task Metadata()
    {
        var drive = Drive(6, 3);
        StorageApplicationPermissions.FutureAccessList.Add(drive.Files[0], "usb-track-test");
        drive.Files[1].DateCreated = new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var source = new LocalFileSource();
        var albums = await source.GetAlbumsAsync(0, 10);
        Check(albums.Count == 2 && albums[0].TrackCount == 3, "album grouping/dedup");
        Check(albums[0].DateCreated == drive.Files[1].DateCreated && albums[0].Year == 2024, "album dates/year");
        var tracks = await source.GetAlbumTracksAsync(albums[0].Id);
        Check(tracks.Count == 3 && tracks[0].Id == "usb:usb-track-test" && tracks[0].Title == "0", "token precedence/title fallback");
        Check(tracks[1].Id == "usb:path:%2Fusb%2F1.flac" && tracks[1].TrackNumber == 2, "path/ordering");
        Check(tracks[1].Format == AudioFormat.Flac && tracks[1].BitDepth == 24 && tracks[1].SampleRate == 48000 && tracks[1].Bitrate == 320000 && tracks[1].SizeBytes == 10000 && tracks[1].Duration == TimeSpan.FromSeconds(123), "quality metadata");
        Check(LocalFileUri.TryGetRef(await source.ResolveStreamUriAsync(tracks[1]), out var fileRef) && fileRef.Value == "/usb/1.flac", "actual playback path identity");
        Check((await source.SearchTracksAsync("0")).Any(t => t.Id == tracks[0].Id), "filename search");
        Check((await source.GetAlbumTracksAsync("usb:missing")).Count == 0, "unknown album");
        Check((await source.GetAlbumsAsync(1, 1)).Single().Id == albums[1].Id, "offset/limit order");
    }
    private static async Task RepeatedQueries()
    {
        Drive(2000, 10);
        var source = new LocalFileSource();
        var albums = await source.GetAlbumsAsync(0, int.MaxValue);
        MusicProperties.Reads = 0;
        var watch = Stopwatch.StartNew();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < albums.Count; i += 20)
            Check((await source.GetAlbumsAsync(i, 20)).Count == 20, "page");
        foreach (var album in albums)
            Check((await source.GetAlbumTracksAsync(album.Id)).Count == 10, "album members");
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        watch.Stop();
        Console.WriteLine($"QUERY 2000 files/{albums.Count} albums: {MusicProperties.Reads} tag reads; {allocated} managed bytes; {watch.Elapsed.TotalMilliseconds:F2} ms (fake storage)");
        Check(MusicProperties.Reads == 0, "catalog queries must not re-read projected tag properties");
    }
    private static async Task CancelledWaiter()
    {
        var drive = Drive(1, 1);
        var pending = new TaskCompletionSource<IReadOnlyList<StorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        drive.FilesOverride = (_, _) => pending.Task;
        var source = new LocalFileSource();
        using var owner = new CancellationTokenSource();
        using var joiner = new CancellationTokenSource();
        var first = source.GetAlbumsAsync(0, 10, owner.Token);
        var second = source.GetAlbumsAsync(0, 10, joiner.Token);
        try
        {
            joiner.Cancel();
            try { await second.WaitAsync(TimeSpan.FromSeconds(1)); throw new Exception("canceled joiner succeeded"); }
            catch (OperationCanceledException) { }
            Check(!first.IsCompleted, "canceling joiner must not cancel active builder");
        }
        finally { pending.TrySetResult(drive.Files); }
        Check((await first).Count == 1, "active build still succeeds");
    }
    private static async Task RetiredBuildDrains()
    {
        var drive = Drive(1, 1);
        var pending = new TaskCompletionSource<IReadOnlyList<StorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        drive.FilesOverride = (_, _) => Interlocked.Increment(ref requests) == 1
            ? pending.Task : Task.FromResult<IReadOnlyList<StorageFile>>(drive.Files);
        var source = new LocalFileSource();
        var first = source.GetAlbumsAsync(0, 10);
        source.ReleaseIndex();
        var second = source.GetAlbumsAsync(0, 10);
        try
        {
            Check(Volatile.Read(ref requests) == 1 && !second.IsCompleted, "retired page still running; replacement scan overlapped it");
        }
        finally { pending.TrySetResult(drive.Files); }
        try { await first; throw new Exception("retired build succeeded"); }
        catch (OperationCanceledException) { }
        Check((await second.WaitAsync(TimeSpan.FromSeconds(2))).Count == 1, "replacement publishes");
        Check(requests == 2, "exactly one replacement build");
    }
    private static async Task CancelledOwnerDoesNotCancelJoiningCrawl()
    {
        var drive = Drive(1, 1);
        var pending = new TaskCompletionSource<IReadOnlyList<StorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        drive.FilesOverride = (_, _) => pending.Task;
        var source = new LocalFileSource();
        using var owner = new CancellationTokenSource();
        var first = source.GetAlbumsAsync(0, 10, owner.Token);
        var second = source.GetAlbumsAsync(0, 10);
        owner.Cancel();
        try
        {
            try { await first.WaitAsync(TimeSpan.FromSeconds(1)); throw new Exception("owner should cancel"); }
            catch (OperationCanceledException) { }
            Check(!second.IsCompleted, "joining crawl remains attached");
        }
        finally { pending.TrySetResult(drive.Files); }
        Check((await second.WaitAsync(TimeSpan.FromSeconds(2))).Count == 1, "joining crawl should receive the shared result");
    }
    private static async Task LastWaiterRetiresAbandonedWork()
    {
        var drive = Drive(1, 1);
        var pending = new TaskCompletionSource<IReadOnlyList<StorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        drive.FilesOverride = (_, _) => Interlocked.Increment(ref requests) == 1
            ? pending.Task : Task.FromResult<IReadOnlyList<StorageFile>>(drive.Files);
        var source = new LocalFileSource();
        using var ct = new CancellationTokenSource();
        var first = source.GetAlbumsAsync(0, 10, ct.Token);
        ct.Cancel();
        try
        {
            try { await first.WaitAsync(TimeSpan.FromSeconds(1)); throw new Exception("owner should cancel"); }
            catch (OperationCanceledException) { }
            var next = source.GetAlbumsAsync(0, 10);
            Check(requests == 1 && !next.IsCompleted, "abandoned work is draining before replacement");
            pending.SetResult(drive.Files);
            Check((await next.WaitAsync(TimeSpan.FromSeconds(2))).Count == 1 && requests == 2, "replacement must use a new live generation");
        }
        finally { pending.TrySetResult(drive.Files); }
    }
    private static async Task StaleProbe(bool rebuild)
    {
        Drive(2, 2);
        var source = new LocalFileSource();
        var album = (await source.GetAlbumsAsync(0, 10)).Single();
        source.ReleaseIndex();
        var old = new TaskCompletionSource<StorageFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        StorageFile.ResolveOverride = _ => old.Task;
        try
        {
            var first = source.ProbeVolumesAsync();
            Check(!first.IsCompleted, "expected blocked probe");
            StorageFile.ResolveOverride = null;
            if (rebuild) await source.GetAlbumsAsync(0, 10);
            else await source.ProbeVolumesAsync();
            Check(source.IsReachable(album), "new observation did not publish");
            old.SetException(new System.IO.FileNotFoundException());
            await first;
            Check(source.IsReachable(album), "older failure hid the newly reachable drive");
        }
        finally { StorageFile.ResolveOverride = null; }
    }
    private static Task ProbeAfterRebuild() => StaleProbe(true);
    private static Task ProbeAfterProbe() => StaleProbe(false);

    public static async Task<int> Main(string[] args)
    {
        int failures = 0;
        var tests = args.SequenceEqual(new[] { "--query-only" })
            ? new Func<Task>[] { RepeatedQueries }
            : args.SequenceEqual(new[] { "--probe-only" })
            ? new Func<Task>[] { ProbeAfterRebuild, ProbeAfterProbe }
            : new Func<Task>[] { Metadata, RepeatedQueries, CancelledWaiter, RetiredBuildDrains, CancelledOwnerDoesNotCancelJoiningCrawl, LastWaiterRetiresAbandonedWork };
        foreach (var test in tests)
        {
            try { await test(); Console.WriteLine("PASS " + test.Method.Name); }
            catch (Exception e) { failures++; Console.WriteLine("FAIL " + test.Method.Name + ": " + e.Message); }
        }
        return failures == 0 ? 0 : 1;
    }
}
