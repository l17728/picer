using System.IO;
using System.Windows.Media.Imaging;

namespace Picer.App.Services;

internal static class ThumbnailBitmapLoader
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Picer.Core.Gateway.RemoteThumbnailCache, DecodedCache> Decoded = new();

    private sealed class DecodedCache
    {
        private sealed record Entry(string Path, long Stamp, BitmapImage Bitmap, long Cost);
        private const long Budget = 24L * 1024 * 1024;
        private readonly LinkedList<Entry> _lru = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> _items = new();
        private long _used, _requests, _memory, _disk;

        public BitmapImage? Find(string? path, long stamp)
        {
            lock (_items)
            {
                BitmapImage? result = null;
                if (ThumbnailLookahead.MemoryBusy)
                {
                    _items.Clear();
                    _lru.Clear();
                    _used = 0;
                }
                else if (path is not null && _items.TryGetValue(path, out var node))
                {
                    if (node.Value.Stamp == stamp)
                    {
                        _lru.Remove(node);
                        _lru.AddLast(node);
                        result = node.Value.Bitmap;
                    }
                    else Remove(node);
                }
                if (result is not null) _memory++;
                else if (path is not null) _disk++;
                if (++_requests % 64 == 0)
                    Picer.Core.Logging.AppLogger.Info($"Thumbnail hits requests={_requests}; memory={_memory}; disk={_disk}; misses={_requests - _memory - _disk}; decodedBytes={_used}");
                return result;
            }
        }

        public void Put(string path, long stamp, BitmapImage bitmap)
        {
            var cost = (long)bitmap.PixelWidth * bitmap.PixelHeight * 4;
            if (stamp <= 0 || cost <= 0 || cost > Budget || ThumbnailLookahead.MemoryBusy) return;
            lock (_items)
            {
                if (_items.TryGetValue(path, out var old)) Remove(old);
                while ((_used + cost > Budget || _items.Count >= 128) && _lru.First is { } node) Remove(node);
                _items.Add(path, _lru.AddLast(new Entry(path, stamp, bitmap, cost)));
                _used += cost;
            }
        }

        private void Remove(LinkedListNode<Entry> node)
        {
            _items.Remove(node.Value.Path);
            _lru.Remove(node);
            _used -= node.Value.Cost;
        }
    }

    public static async Task<BitmapImage?> LoadRemoteAsync(Picer.Core.Gateway.RemoteThumbnailCache cache,
        Picer.Core.Models.ImageRecord record, Func<CancellationToken, Task<Stream?>> source,
        CancellationToken token, bool prefetch = false, TimeSpan deferMiss = default,
        SemaphoreSlim? missSlots = null)
    {
        using var trace = new Picer.Core.Logging.MediaReadTrace("thumbnail-bitmap");
        token.ThrowIfCancellationRequested();
        var memory = Decoded.GetOrCreateValue(cache);
        var cached = cache.TryGet(record);
        if (!prefetch && cached is not null) cache.ObserveVisibleHit(cached);
        if (memory.Find(cached, cached is null ? 0 : File.GetLastWriteTimeUtc(cached).Ticks) is { } ready)
        {
            trace.Mark("memory_hit");
            return ready;
        }
        trace.Mark(cached is null ? "miss" : "disk_hit");
        if (cached is null && deferMiss > TimeSpan.Zero)
            await Task.Delay(deferMiss, token).ConfigureAwait(false);
        for (var attempt = 0; ; attempt++)
        {
            var path = cached;
            if (path is null)
            {
                if (missSlots is not null) await missSlots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    path = await cache.GetOrDownloadAsync(record, source, token, prefetch).ConfigureAwait(false);
                }
                finally { missSlots?.Release(); }
            }
            if (path is null) return null;
            try
            {
                var stamp = File.GetLastWriteTimeUtc(path).Ticks;
                var image = await Task.Run(() => Load(cache.OpenReadPath(path)), token).ConfigureAwait(false);
                memory.Put(path, stamp, image);
                trace.Mark("decoded");
                return image;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                cache.Invalidate(record);
                if (attempt > 0 || cached is null) throw;
                trace.Mark("invalidated");
                cached = null;
            }
        }
    }
    public static BitmapImage Load(string path)
    {
        // Own the stream explicitly: a failed WPF URI decode can otherwise
        // retain a file handle and prevent invalidating the corrupt cache.
        return Load(File.OpenRead(path));
    }

    public static BitmapImage Load(Stream source)
    {
        using (source)
        {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 256;
        image.StreamSource = source;
        image.EndInit();
        image.Freeze();
        return image;
        }
    }
}
