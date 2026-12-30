using System.IO;
using System.Windows.Media.Imaging;

namespace Picer.App.Services;

internal static class ThumbnailBitmapLoader
{
    public static async Task<BitmapImage?> LoadRemoteAsync(Picer.Core.Gateway.RemoteThumbnailCache cache,
        Picer.Core.Models.ImageRecord record, Func<CancellationToken, Task<Stream?>> source,
        CancellationToken token, bool prefetch = false, TimeSpan deferMiss = default,
        SemaphoreSlim? missSlots = null)
    {
        using var trace = new Picer.Core.Logging.MediaReadTrace("thumbnail-bitmap");
        var cached = cache.TryGet(record);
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
                var image = await Task.Run(() => Load(cache.OpenReadPath(path)), token).ConfigureAwait(false);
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
