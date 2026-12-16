using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Picer.App.Services;
using Picer.Core.Data;
using Picer.Core.Gateway;
using Picer.Core.Security;

namespace Picer.E2E;

public sealed class SharedImageAssetsTests
{
    [Fact]
    public async Task RelayOriginalPhotoUsesVersionedRanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-relay-original-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var data = RandomNumberGenerator.GetBytes(300_000);
            var hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            using var transport = new RelayPhotoHandler(data);
            using var client = new HttpClient(transport) { BaseAddress = new Uri("https://fixture.invalid/") };
            using var gateway = new HttpIndexGateway(client) { UsesRelay = true };
            var original = await SharedImageAssets.GetCachedAsync(new PlayableMediaCache(root), "relay", hash,
                gateway, 7, "photo.jpg", hash, preview: false, default);
            Assert.Equal(data, await File.ReadAllBytesAsync(original));
            Assert.Equal(1, transport.MetadataCalls);
            Assert.True(transport.RangeCalls > 1);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class RelayPhotoHandler(byte[] data) : HttpMessageHandler
    {
        public int MetadataCalls;
        public int RangeCalls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string version = "\"photo-version\"";
            HttpResponseMessage response;
            if (request.Method == HttpMethod.Head)
            {
                Interlocked.Increment(ref MetadataCalls);
                response = new(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                response.Content.Headers.ContentLength = data.Length;
                response.Headers.Add("X-Picer-Media-Streaming", "1");
            }
            else
            {
                var range = Assert.Single(request.Headers.Range!.Ranges);
                Assert.Equal(version, Assert.Single(request.Headers.IfMatch).ToString());
                Interlocked.Increment(ref RangeCalls);
                var offset = (int)range.From!.Value;
                var length = (int)(range.To!.Value - offset + 1);
                response = new(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data, offset, length) };
                response.Content.Headers.ContentRange = new(range.From.Value, range.To.Value, data.Length);
            }
            response.Headers.ETag = new(version);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task VideoFaceThumbnailDoesNotRetainAnUnboundedFullFrame()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-face-crop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "frame.png");
            var source = System.Windows.Media.Imaging.BitmapSource.Create(1000, 1000, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, new byte[4000000], 4000);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
            using (var output = File.Create(path)) encoder.Save(output);
            var face = new Picer.Core.Video.VideoFaceTimelineRecord(0, path, new(.1f, .1f, .7f, .7f), 1, 1, null, null, null, null, null, null);
            var item = new Picer.App.ViewModels.VideoFaceItemViewModel(face);
            await item.LoadThumbnailAsync();
            var thumbnail = Assert.IsType<System.Windows.Media.Imaging.WriteableBitmap>(item.Thumbnail);
            Assert.True(thumbnail.IsFrozen);
            Assert.InRange(thumbnail.PixelWidth, 1, 256); Assert.InRange(thumbnail.PixelHeight, 1, 256);
            File.Delete(path);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RemoteVideoFaceCropUsesAlreadyMaterializedServerFrameWithoutMirrorLookup()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-remote-face-crop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var serverFrame = Path.Combine(root, "server-frame.png");
            var source = System.Windows.Media.Imaging.BitmapSource.Create(64, 64, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, new byte[64 * 64 * 4], 64 * 4);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
            using (var output = File.Create(serverFrame)) encoder.Save(output);
            var services = new Picer.App.ClientServices
            {
                ServiceMode = true,
                RemoteThumbnails = new RemoteThumbnailCache(root)
            };
            var face = new Picer.Core.Video.VideoFaceTimelineRecord(0, "server-path-not-on-this-client.jpg",
                new(.1f, .1f, .7f, .7f), 1, 12, null, null, null, null, null, null);
            var item = new Picer.App.ViewModels.VideoFaceItemViewModel(face, services, serverFrame);

            await item.LoadThumbnailAsync();

            Assert.True(item.HasThumbnail);
            Assert.False(item.IsThumbnailLoading);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task VideoDetailsAndPeopleReuseTheSamePersistentFrame()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-shared-frame-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1sAAAAASUVORK5CYII=");
            var handler = new Handler(bytes);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/") };
            using var gateway = new HttpIndexGateway(client);
            var services = new Picer.App.ClientServices { Gateway = gateway, RemoteThumbnails = new(root), RemoteVideoCacheRoot = root };
            var video = new Picer.Core.Video.VideoRecord(7, 1, "remote.mp4", 10, DateTime.UtcNow, 1, 10, 10, null, null, "active") { Sha256 = new string('a', 64) };
            var frame = new Picer.Core.Video.VideoKeyframe(0, "remote-frame.jpg") { Id = 11 };
            var one = await RemoteKeyframeAssets.GetAsync(services, video, frame, 0, default, prefetch: true);
            var two = await RemoteKeyframeAssets.GetAsync(services, video, frame, 0, default);
            Assert.NotNull(one); Assert.Equal(one, two); Assert.Equal(1, handler.Calls);
            var secondReference = await RemoteKeyframeAssets.GetAsync(services, video with { Id = 8 }, frame, 0, default);
            Assert.Equal(one, secondReference); Assert.Equal(1, handler.Calls);
            Assert.NotEqual(one, await RemoteKeyframeAssets.GetAsync(services, video with { Sha256 = new string('b', 64) }, frame, 0, default));
            Assert.Equal(2, handler.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LegacyRemoteKeyframeIsRemovedAfterEncryptedSharedCacheMigration()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-keyframe-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1sAAAAASUVORK5CYII=");
            var handler = new Handler(data);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/") };
            using var gateway = new HttpIndexGateway(client);
            using var cache = new RemoteThumbnailCache(root, new MediaFileCipher(key));
            using var database = new PicerDatabase(Path.Combine(root, "mirror.db"));
            var source = database.AddSource(root);
            var repository = new Picer.Core.Video.VideoRepository(database);
            var videoPath = Path.Combine(root, "remote.mp4");
            await File.WriteAllBytesAsync(videoPath, [1, 2, 3]);
            var video = repository.Upsert(source.Id, videoPath);
            var frame = new Picer.Core.Video.VideoKeyframe(0, "remote-frame.jpg", 15, 11);
            repository.SaveKeyframes(video.Id, [frame]);
            var services = new Picer.App.ClientServices { Gateway = gateway, RemoteThumbnails = cache, RemoteVideoCacheRoot = root, Videos = repository };
            var legacy = Path.Combine(root, "remote-video-keyframes", video.Id.ToString(), "v2-11-0-15.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
            await File.WriteAllBytesAsync(legacy, data);

            var catalog = new Dictionary<long, (Picer.Core.Video.VideoRecord Video, Picer.Core.Video.VideoKeyframe[] Frames)>
            { [video.Id] = (video, [frame]) };
            var migration = await RemoteKeyframeAssets.MigrateLegacyCacheAsync(services, catalog, default);
            var cached = cache.TryGet(RemoteKeyframeAssets.Key(video, frame));

            Assert.Equal(new(1, 0, 0), migration);
            Assert.NotNull(cached);
            Assert.False(File.Exists(legacy));
            Assert.Equal(0, handler.Calls);
            var stored = await File.ReadAllBytesAsync(cached!);
            using var verifier = new MediaFileCipher(key);
            Assert.True(verifier.IsEncrypted(stored));
            var plaintext = verifier.UnprotectOrReadLegacy(stored, Path.GetFileName(cached!), out _);
            try { Assert.Equal(data, plaintext); }
            finally
            {
                CryptographicOperations.ZeroMemory(stored);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task OriginalViewersShareDownloadsButSpacesAndPreviewVariantsStaySeparate()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-shared-original-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1sAAAAASUVORK5CYII=");
            var hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var handler = new Handler(data);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/") };
            using var gateway = new HttpIndexGateway(client);
            var cache = new PlayableMediaCache(root);
            Task<string> Open(string space, long id, bool preview = false) => SharedImageAssets.GetCachedAsync(
                cache, space, hash, gateway, id, "photo.jpg", hash, preview, default);
            var together = await Task.WhenAll(Open("space-a", 1), Open("space-a", 2));
            Assert.Equal(together[0], together[1]); Assert.Equal(1, handler.Calls);
            Assert.Equal(together[0], await Open("space-a", 1)); Assert.Equal(1, handler.Calls);
            Assert.NotEqual(together[0], await Open("space-b", 1));
            Assert.NotEqual(together[0], await Open("space-a", 1, true));
            Assert.Equal(3, handler.Calls);
            Assert.Equal(data, await File.ReadAllBytesAsync(together[0]));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class Handler(byte[] data) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }
}
