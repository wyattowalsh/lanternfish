// Test-only storage seams: no Windows APIs, actual USB I/O, or native memory.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Search;

namespace System
{
    internal static class FakeAsTask
    {
        public static Task<T> AsTask<T>(this Task<T> task, CancellationToken ct = default) => task.WaitAsync(ct);
    }
}
namespace Windows.Storage.Search
{
    public enum CommonFolderQuery { DefaultQuery }
    public enum CommonFileQuery { DefaultQuery }
}
namespace Windows.Storage.FileProperties
{
    public sealed class MusicProperties
    {
        public static long Reads;
        public string RawArtist = "Artist", RawAlbum = "Album", RawTitle = "Title";
        public string Artist { get { Interlocked.Increment(ref Reads); return RawArtist; } }
        public string Album { get { Interlocked.Increment(ref Reads); return RawAlbum; } }
        public string Title { get { Interlocked.Increment(ref Reads); return RawTitle; } }
        public uint Year => 2024;
        public uint TrackNumber { get; set; }
        public TimeSpan Duration => TimeSpan.FromSeconds(123);
    }
    public sealed class StorageItemContentProperties
    {
        public MusicProperties Music { get; } = new();
        public Func<Task<MusicProperties>>? MusicOverride;
        public Task<MusicProperties> GetMusicPropertiesAsync() => MusicOverride?.Invoke() ?? Task.FromResult(Music);
        public Task<IDictionary<string, object>> RetrievePropertiesAsync(IEnumerable<string> keys) =>
            Task.FromResult<IDictionary<string, object>>(new Dictionary<string, object>
            {
                ["System.Audio.SampleSize"] = 24u, ["System.Audio.SampleRate"] = 48000u,
                ["System.Audio.EncodingBitrate"] = 320000u, ["System.Size"] = 10000ul
            });
    }
}
namespace Windows.Storage
{
    public sealed class StorageFile
    {
        public string Path { get; set; } = "";
        public string FileType { get; set; } = ".flac";
        public string DisplayName => System.IO.Path.GetFileNameWithoutExtension(Path);
        public DateTimeOffset DateCreated { get; set; } = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public StorageItemContentProperties Properties { get; } = new();
        public static Func<string, Task<StorageFile>>? ResolveOverride;
        public static Task<StorageFile> GetFileFromPathAsync(string path) =>
            ResolveOverride?.Invoke(path) ?? Task.FromResult(new StorageFile { Path = path });
        public Task<StorageFolder?> GetParentAsync() => Task.FromResult<StorageFolder?>(null);
    }
    public sealed class StorageFolder
    {
        public List<StorageFile> Files { get; } = new();
        public List<StorageFolder> Folders { get; } = new();
        public Func<uint, uint, Task<IReadOnlyList<StorageFile>>>? FilesOverride;
        public Task<IReadOnlyList<StorageFile>> GetFilesAsync(CommonFileQuery query, uint offset, uint size) =>
            FilesOverride?.Invoke(offset, size) ?? Task.FromResult<IReadOnlyList<StorageFile>>(Files.Skip((int)offset).Take((int)size).ToArray());
        public Task<IReadOnlyList<StorageFolder>> GetFoldersAsync(CommonFolderQuery query, uint offset, uint size) =>
            Task.FromResult<IReadOnlyList<StorageFolder>>(Folders.Skip((int)offset).Take((int)size).ToArray());
        public Task<StorageFile> GetFileAsync(string name) => throw new System.IO.FileNotFoundException();
    }
    public static class KnownFolders { public static StorageFolder RemovableDevices { get; set; } = new(); }
    public static class FileIO { public static Task<Streams.Buffer> ReadBufferAsync(StorageFile file) => throw new NotSupportedException(); }
}
namespace Windows.Storage.AccessCache
{
    public sealed class AccessList
    {
        public sealed class Entry
        {
            public string Metadata { get; set; } = "";
            public string Token { get; set; } = "";
        }
        public List<Entry> Entries { get; } = new();
        public Dictionary<string, StorageFile> Files { get; } = new();
        public void Add(StorageFile file, string metadata)
        {
            Entries.Add(new Entry { Metadata = metadata, Token = metadata });
            Files.Add(metadata, file);
        }
        public Task<StorageFile> GetFileAsync(string token) => Task.FromResult(Files[token]);
    }
    public static class StorageApplicationPermissions { public static AccessList FutureAccessList { get; set; } = new(); }
}
namespace Windows.Storage.Pickers
{
    public enum PickerViewMode { List }
    public enum PickerLocationId { ComputerFolder }
    public sealed class FileOpenPicker
    {
        public PickerViewMode ViewMode { get; set; }
        public PickerLocationId SuggestedStartLocation { get; set; }
        public List<string> FileTypeFilter { get; } = new();
        public Task<IReadOnlyList<StorageFile>> PickMultipleFilesAsync() => throw new NotSupportedException();
    }
}
namespace Windows.Storage.Streams
{
    public sealed class Buffer { public uint Length => 0; }
    public sealed class DataReader : IDisposable
    {
        public static DataReader FromBuffer(Buffer buffer) => new();
        public void ReadBytes(byte[] bytes) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
namespace Lanternfish.Playback
{
    public static class AppForegroundState { public static bool IsForeground { get; set; } = true; }
}
namespace Lanternfish.Core
{
    public static class ArtCache
    {
        public static Uri BuildLocalThumbnailUri(LocalFileRef fileRef) =>
            new Uri("winrt-local-thumbnail:///" + Uri.EscapeDataString(fileRef.Encode()));
    }
}
