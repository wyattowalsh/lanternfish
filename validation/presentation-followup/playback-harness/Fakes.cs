using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lanternfish.Core.Models;
using Windows.Media.Core;

// Only the surface used by PlaybackEngine. No buffering, decoding or media-thread simulation.
namespace Lanternfish.Core.Sources
{
    public interface IMusicSource
    {
        string SourceId { get; }
        Task<Uri> ResolveStreamUriAsync(Track track);
    }
    public sealed class Source : IMusicSource
    {
        public string SourceId => "test";
        public int Calls;
        private int _transient;
        public readonly TaskCompletionSource<Uri> Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static readonly Uri Url = new("https://example.invalid/track");
        public static readonly Uri File = new("file:///local");
        private readonly Task<Uri> _url = Task.FromResult(Url);
        public Task<Uri> ResolveStreamUriAsync(Track track)
        {
            Calls++;
            return track.Id switch
            {
                "blocked" => Blocked.Task,
                "transient" when ++_transient == 1 => throw new InvalidOperationException("retry"),
                "dead" => throw new InvalidOperationException("offline"),
                "file" => Task.FromResult(File),
                _ => _url
            };
        }
    }
}
namespace Lanternfish.Core.Library
{
    public sealed class TrackMergeResult
    {
        public Track Primary { get; init; } = null!;
        public IReadOnlyList<Track> Candidates { get; init; } = Array.Empty<Track>();
    }
}
namespace Lanternfish.Core
{
    public static class ArtCache { public static bool IsLocalThumbnailUri(Uri uri) => false; }
    public struct LocalFileRef
    {
        public Task<Windows.Storage.StorageFile> ResolveAsync() => Task.FromResult(new Windows.Storage.StorageFile());
    }
    public static class LocalFileUri
    {
        public static bool TryGetRef(Uri uri, out LocalFileRef file) { file = default; return uri.IsFile; }
    }
}
namespace Windows.Storage { public class StorageFile { } }
namespace Windows.Storage.AccessCache { }
namespace Windows.Storage.Streams
{
    public static class RandomAccessStreamReference { public static object CreateFromUri(Uri uri) => uri; }
}
namespace Windows.Media { public enum MediaPlaybackType { Music } }
namespace Windows.Media.Core
{
    public class MediaBindingEventArgs
    {
        public Uri? Uri;
        public Storage.StorageFile? File;
        public bool CompleteCalled;
        public MediaBindingEventArgs GetDeferral() => this;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete() { CompleteCalled = true; Completion.SetResult(true); }
        public void SetUri(Uri uri) => Uri = uri;
        public void SetStorageFile(Storage.StorageFile file) => File = file;
    }
    public class MediaBinder
    {
        public event Action<MediaBinder, MediaBindingEventArgs>? Binding;
        public MediaBindingEventArgs Bind()
        {
            var args = new MediaBindingEventArgs();
            Binding!.Invoke(this, args);
            return args;
        }
    }
    public class MediaSource
    {
        public MediaBinder? Binder;
        public static MediaSource CreateFromUri(Uri uri) => new();
        public static MediaSource CreateFromStorageFile(Storage.StorageFile file) => new();
        public static MediaSource CreateFromMediaBinder(MediaBinder binder) => new() { Binder = binder };
    }
}
namespace Windows.Media.Playback
{
    public class MediaPlaybackItem
    {
        public MediaSource Source;
        public MediaPlaybackItem(MediaSource source) => Source = source;
        public MediaPlaybackItem GetDisplayProperties() => this;
        public MediaPlaybackItem MusicProperties => this;
        public string Title = "", Artist = "", AlbumTitle = "";
        public object? Thumbnail;
        public MediaPlaybackType Type;
        public void ApplyDisplayProperties(MediaPlaybackItem props) { }
    }
    public sealed class CurrentMediaPlaybackItemChangedEventArgs { public MediaPlaybackItem? NewItem; }
    public class Items : List<MediaPlaybackItem>
    {
        public int Lookups;
        public Action? OnFirst;
        public new void Add(MediaPlaybackItem item)
        {
            base.Add(item);
            if (Count == 1) OnFirst?.Invoke();
        }
        public new int IndexOf(MediaPlaybackItem item) { Lookups++; return base.IndexOf(item); }
    }
    public class MediaPlaybackList
    {
        public Items Items { get; } = new();
        public bool AutoAdvance;
        public MediaPlaybackList() { Items.OnFirst = () => { if (AutoAdvance) MoveTo(0); }; }
        public bool AutoRepeatEnabled, ShuffleEnabled;
        public uint CurrentItemIndex = uint.MaxValue;
        public MediaPlaybackItem? CurrentItem => CurrentItemIndex < Items.Count ? Items[(int)CurrentItemIndex] : null;
        public event Action<MediaPlaybackList, CurrentMediaPlaybackItemChangedEventArgs>? CurrentItemChanged;
        public void MoveTo(uint index)
        {
            CurrentItemIndex = index;
            CurrentItemChanged?.Invoke(this, new CurrentMediaPlaybackItemChangedEventArgs { NewItem = CurrentItem });
        }
        public void MoveNext() { if (CurrentItemIndex + 1 < Items.Count) MoveTo(CurrentItemIndex + 1); }
        public void MovePrevious() { if (CurrentItemIndex > 0) MoveTo(CurrentItemIndex - 1); }
    }
    public class MediaPlayerFailedEventArgs
    {
        public Exception? ExtendedErrorCode;
        public string Error = "failed";
    }
    public class MediaPlayer : IDisposable
    {
        public bool AutoPlay, IsEnabled, IsLoopingEnabled;
        public TimeSpan NaturalDuration, Position;
        public MediaPlayer CommandManager => this;
        public MediaPlaybackList Source = null!;
        public MediaPlayer PlaybackSession => this;
        public event Action<MediaPlayer, MediaPlayerFailedEventArgs>? MediaFailed;
        public void Fail() => MediaFailed?.Invoke(this, new MediaPlayerFailedEventArgs());
        public void Play() { }
        public void Pause() { }
        public void AddAudioEffect(string name, bool optional, object? options) { }
        public void RemoveAllEffects() { }
        public void Dispose() { }
    }
}
