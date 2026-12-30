using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Picer.Core.Gateway;
using Picer.Core.Imaging;
using Picer.Core.Video;

namespace Picer.Tests;

public sealed class MediaStreamingTests
{
    [Fact]
    public async Task KeyframeUsesIndependentBinaryMediaChannel()
    {
        using var fixture = new GatewayServiceFixture();
        await using var agent = await TestAgent.StartAsync(fixture);
        var videoPath = Path.Combine(fixture.Root,"frame-video.mp4");
        await File.WriteAllBytesAsync(videoPath,[1]);
        var framePath = Path.Combine(fixture.Root,"frame.jpg");
        byte[] expected=[1,2,3,4,5]; await File.WriteAllBytesAsync(framePath,expected);
        var repository = new VideoRepository(fixture.Db);
        var video=repository.Upsert(fixture.SourceId,videoPath);
        repository.SaveKeyframes(video.Id,[new VideoKeyframe(0,framePath)]);
        var frame=Assert.Single(repository.GetKeyframes(video.Id));
        using var gateway=new HttpIndexGateway(fixture.BaseUrl,"picer-test-token",fixture.SpkiPin);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var leases=new List<(long Id,RemoteMediaInfo Info)>();
        for(var index=0;index<4;index++)
        {
            var path=Path.Combine(fixture.Root,$"playing-{index}.mp4"); await File.WriteAllBytesAsync(path,[(byte)index]);
            var playing=repository.Upsert(fixture.SourceId,path);
            leases.Add((playing.Id,await gateway.GetMediaInfoAsync(playing.Id,true,timeout.Token)));
        }
        await using var stream=await gateway.OpenVideoKeyframeAsync(frame.Id,timeout.Token);
        Assert.NotNull(stream);
        using var copy=new MemoryStream(); await stream.CopyToAsync(copy,timeout.Token);
        Assert.Equal(expected,copy.ToArray());
        Assert.Equal(5,agent.MediaConnections);
        await using var playback=await gateway.OpenMediaRangeAsync(leases[0].Id,true,leases[0].Info,0,1,timeout.Token);
        var firstByte=new byte[1]; await playback.ReadExactlyAsync(firstByte,timeout.Token);
        Assert.Equal(5,agent.MediaConnections); // Keyframe did not evict a playback lease.
    }

    [Fact]
    public async Task AgentReplacementCancelsStalledMediaAndNewRequestsRecover()
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "reconnect.jpg");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 32, 32))
        {
            using var output = File.Create(path);
            image.Write(output, ImageMagick.MagickFormat.Jpeg);
        }
        var info = new FileInfo(path);
        var record = fixture.Db.UpsertImage(new Picer.Core.Models.ImageRecord { SourceId = fixture.SourceId, Path = path,
            FileSize = info.Length, ModifiedUtc = info.LastWriteTimeUtc });
        await using var stalled = await TestAgent.StartAsync(fixture);
        stalled.StallMedia = true;
        using var gateway = new HttpIndexGateway(fixture.BaseUrl, "picer-test-token", fixture.SpkiPin);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var pending = gateway.OpenPhotoAnalysisInputAsync(record, timeout.Token);
        while (stalled.MediaConnections == 0) await Task.Delay(20, timeout.Token);
        await using var recovered = await TestAgent.StartAsync(fixture);
        // The read-only client may recover on its bounded retry after the old handshake is cancelled.
        await using var result = await pending.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(result);
        using var copy = new MemoryStream(); await result.CopyToAsync(copy, timeout.Token);
        Assert.True(copy.Length > 0);
        Assert.True(recovered.MediaConnections > 0);
    }

    [Fact]
    public async Task IdlePoolDoesNotStarveNewFilesBeyondConnectionLimit()
    {
        using var fixture = new GatewayServiceFixture();
        await using var agent = await TestAgent.StartAsync(fixture);
        using var gateway = new HttpIndexGateway(fixture.BaseUrl, "picer-test-token", fixture.SpkiPin);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var opened = new List<(long Id, RemoteMediaInfo Info)>();
        for (var i = 0; i < 7; i++)
        {
            var path = Path.Combine(fixture.Root, $"pool-{i}.mp4");
            await File.WriteAllBytesAsync(path, [(byte)i], deadline.Token);
            var video = new VideoRepository(fixture.Db).Upsert(fixture.SourceId, path);
            opened.Add((video.Id, await gateway.GetMediaInfoAsync(video.Id, true, deadline.Token)));
        }
        Assert.Equal(7, agent.MediaConnections);
        for (var i = 0; i < opened.Count; i++)
        {
            var item = opened[i];
            await using var stream = await gateway.OpenMediaRangeAsync(item.Id, true, item.Info, 0, 1, deadline.Token);
            var buffer = new byte[1]; await stream.ReadExactlyAsync(buffer, deadline.Token);
            Assert.Equal((byte)i, buffer[0]);
        }
        foreach (var item in opened) await gateway.ManageMediaLeaseAsync(item.Info.ETag, true, deadline.Token);
        await agent.WaitForIdleAsync();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AnalysisInputIsPreparedAtSourceWithIdentityAndPrivacyChecks(bool supported, bool changed)
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "analysis.jpg");
        using (var pixels = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 3000, 2000))
        {
            var exif = new ImageMagick.ExifProfile();
            exif.SetValue(ImageMagick.ExifTag.Artist, "private-analysis-test-marker");
            pixels.SetProfile(exif);
            using var output = File.Create(path);
            pixels.Write(output, ImageMagick.MagickFormat.Jpeg);
        }
        var original = await File.ReadAllBytesAsync(path);
        var image = fixture.Db.UpsertImage(new Picer.Core.Models.ImageRecord
        {
            SourceId = fixture.SourceId, Path = path, FileSize = original.Length,
            ModifiedUtc = File.GetLastWriteTimeUtc(path), Width = 3000, Height = 2000,
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original))
        });
        if (changed)
        {
            original[^1] ^= 1;
            await File.WriteAllBytesAsync(path, original);
            File.SetLastWriteTimeUtc(path, image.ModifiedUtc);
        }
        await using var agent = await TestAgent.StartAsync(fixture, analysis: supported);
        using var gateway = new HttpIndexGateway(fixture.BaseUrl, "picer-test-token", fixture.SpkiPin);
        if (changed)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => gateway.OpenPhotoAnalysisInputAsync(image));
            Assert.Equal(0, agent.BytesRead);
        }
        else
        {
            await using var stream = await gateway.OpenPhotoAnalysisInputAsync(image);
            if (!supported) { Assert.Null(stream); Assert.Equal(0, agent.MediaConnections); }
            else
            {
                Assert.NotNull(stream);
                using var bytes = new MemoryStream(); await stream.CopyToAsync(bytes);
                using var decoded = new ImageMagick.MagickImage(bytes.ToArray());
                Assert.InRange(decoded.Width, 1U, 1280U); Assert.InRange(decoded.Height, 1U, 1280U);
                Assert.Null(decoded.GetExifProfile());
                Assert.True(bytes.Length < original.Length);
                Assert.Equal(bytes.Length, agent.BytesRead);
                Assert.Equal(0, agent.OriginalRequests);
            }
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    public async Task SequentialRangesReuseCapableAgentConnectionAndReleaseIt(bool reuse, int connections)
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "reuse.mp4");
        await File.WriteAllBytesAsync(path, new byte[1024]);
        var video = new VideoRepository(fixture.Db).Upsert(fixture.SourceId, path);
        await using var agent = await TestAgent.StartAsync(fixture, reuse: reuse);
        using var gateway = new HttpIndexGateway(fixture.BaseUrl, "picer-test-token", fixture.SpkiPin);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var info = await gateway.GetMediaInfoAsync(video.Id, true, deadline.Token);
        foreach (var offset in new[] { 0, 1023 })
        {
            await using var stream = await gateway.OpenMediaRangeAsync(video.Id, true, info, offset, 1, deadline.Token);
            var bytes = new byte[1]; await stream.ReadExactlyAsync(bytes, deadline.Token);
        }
        Assert.Equal(connections, agent.MediaConnections);
        await gateway.ManageMediaLeaseAsync(info.ETag, true, deadline.Token);
        await agent.WaitForIdleAsync();
        // Receiving the last byte can precede the agent's final metrics callback.
        // Assert accounting after data sessions have drained, for both transports.
        Assert.Equal(2, agent.BytesRead);
        // Control release and the data connection close are independent network messages.
        while (true)
        {
            try { using var writable = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None); break; }
            catch (IOException) { await Task.Delay(20, deadline.Token); }
        }
    }

    [Fact]
    public async Task SequentialPlaybackPrefetchesBoundedWindowAndDrainsOnCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var gateway = new FakeRangeGateway { BeforeRead = async token =>
        {
            if (Interlocked.Increment(ref entered) == 4) started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        } };
        await using var reader = new ParallelMediaReader(gateway, 1, true, await gateway.GetMediaInfoAsync(1, true), 4);
        using var output = new MemoryStream();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var copying = reader.CopyRangeAsync(output, 0, reader.Info.Length, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, gateway.Peak);
        Assert.Equal(4, gateway.Requests);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copying);
        Assert.Equal(0, gateway.Active);
        Assert.Equal(4, gateway.Requests);
    }

    [Fact]
    public async Task RelayVideoFallsBackToSmallRangesAfterLargeRangeFailure()
    {
        var handler = new RelayRangeFallbackHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://relay.invalid/") };
        using var gateway = new HttpIndexGateway(client) { UsesRelay = true };
        var info = new RemoteMediaInfo(2L * HttpIndexGateway.RelayVideoBlockSize, "\"fixture\"", "video/mp4", true);
        await using var reader = new ParallelMediaReader(gateway, 1, true, info);
        await reader.ReadBlockAsync(0, CancellationToken.None);
        await reader.ReadBlockAsync(1, CancellationToken.None);

        Assert.Equal(HttpIndexGateway.RelayVideoBlockSize, handler.RangeSizes[0]);
        Assert.Equal(9, handler.RangeSizes.Count);
        Assert.All(handler.RangeSizes.Skip(1), size => Assert.Equal(HttpIndexGateway.RelayMediaRangeSize, size));
    }

    [Fact]
    public async Task RelayVideoStreamsSmallRangesAfterFallbackWithoutRepeatingDeliveredBytes()
    {
        const int large = HttpIndexGateway.RelayVideoBlockSize;
        const int small = HttpIndexGateway.RelayMediaRangeSize;
        var handler = new RelayRangeFallbackHandler { FailFromOffset = large };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://relay.invalid/") };
        using var gateway = new HttpIndexGateway(client) { UsesRelay = true };
        var info = new RemoteMediaInfo(2L * large, "\"fixture\"", "video/mp4", true);
        await using var reader = new ParallelMediaReader(gateway, 1, true, info, concurrency: 1);
        using var output = new RecordingRangeStream();

        await reader.CopyRangeAsync(output, 0, info.Length, CancellationToken.None);

        Assert.Equal([large, small, small, small, small], output.WriteSizes);
        for (var i = 0; i < info.Length / small; i++)
            Assert.All(output.GetBuffer().AsSpan(i * small, small).ToArray(), b => Assert.Equal((byte)(i + 1), b));
    }

    private sealed class RecordingRangeStream : MemoryStream
    {
        public List<int> WriteSizes { get; } = [];

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteSizes.Add(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class RelayRangeFallbackHandler : HttpMessageHandler
    {
        public List<int> RangeSizes { get; } = [];
        public long FailFromOffset { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var range = request.Headers.Range!.Ranges.Single();
            var size = checked((int)(range.To!.Value - range.From!.Value + 1));
            RangeSizes.Add(size);
            if (size > HttpIndexGateway.RelayMediaRangeSize && range.From.Value >= FailFromOffset)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
            var offset = range.From.Value;
            var content = new byte[size];
            for (var i = 0; i < content.Length; i++)
                content[i] = (byte)((offset + i) / HttpIndexGateway.RelayMediaRangeSize + 1);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(content) };
            response.Headers.ETag = new("\"fixture\"");
            response.Content.Headers.ContentRange = new(range.From.Value, range.To.Value, 2L * HttpIndexGateway.RelayVideoBlockSize);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task PlayerRangeRetriesTransportTimeoutWhileSessionIsActive()
    {
        var attempts = 0;
        var gateway = new FakeRangeGateway
        {
            BeforeRead = _ => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new TaskCanceledException("Transport timed out"))
                : Task.CompletedTask
        };
        await using var reader = new ParallelMediaReader(gateway, 1, true, await gateway.GetMediaInfoAsync(1, true));
        using var output = new MemoryStream();
        await reader.CopyRangeAsync(output, 0, 1, CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Equal(1, output.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8388607)]
    public async Task TinyPlayerProbeReadsOnlyRequestedBytesAndCachesResult(long offset)
    {
        var gateway = new FakeRangeGateway();
        await using var reader = new ParallelMediaReader(gateway, 1, true, await gateway.GetMediaInfoAsync(1, true), 4);
        for (var i = 0; i < 2; i++)
        {
            using var output = new MemoryStream();
            await reader.CopyRangeAsync(output, offset, 1, CancellationToken.None);
            Assert.Equal(1, output.Length);
        }
        Assert.Equal(1, gateway.Requests);
        Assert.Equal(1, gateway.SourceBytes);
    }

    [Fact]
    public async Task PlayableCacheHotHitAndOtherKeyDoNotWaitForSlowDownload()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-cache-concurrency-" + Guid.NewGuid().ToString("N"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<string>? slow = null;
        try
        {
            var cache = new PlayableMediaCache(Path.Combine(root, "remote-assets", "playable"), 1024);
            Task Download(string path, CancellationToken token) => File.WriteAllBytesAsync(path, new byte[8], token);
            var hot = await cache.GetAsync(new string('a', 64), ".mp4", null, Download, deadline.Token);
            slow = cache.GetAsync(new string('b', 64), ".mp4", null, async (path, token) =>
            { entered.TrySetResult(); await release.Task.WaitAsync(token); await Download(path, token); }, deadline.Token);
            await entered.Task.WaitAsync(deadline.Token);
            Assert.Equal(hot, await cache.GetAsync(new string('a', 64), ".mp4", null, Download, deadline.Token).WaitAsync(TimeSpan.FromSeconds(2)));
            await cache.GetAsync(new string('c', 64), ".mp4", null, Download, deadline.Token).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(slow.IsCompleted);
            release.TrySetResult(); await slow;
            PlayableMediaCache.Purge(root);
        }
        finally { release.TrySetResult(); if (slow is not null) { try { await slow; } catch { } } Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PlayablePurgeCancelsAllWritersAndWaitersBeforeDeletingCache()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-cache-purge-" + Guid.NewGuid().ToString("N"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cache = new PlayableMediaCache(Path.Combine(root, "remote-assets", "playable"), 1024);
        var count = 0;
        async Task Download(string path, CancellationToken token)
        {
            await File.WriteAllBytesAsync(path, new byte[8], token);
            if (Interlocked.Increment(ref count) == 2) started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
        var first = cache.GetAsync(new string('a', 64), ".mp4", null, Download, deadline.Token);
        var second = cache.GetAsync(new string('b', 64), ".mp4", null, Download, deadline.Token);
        var same = cache.GetAsync(new string('a', 64), ".mp4", null, Download, deadline.Token);
        try
        {
            await started.Task.WaitAsync(deadline.Token);
            await Task.Run(() => PlayableMediaCache.Purge(root)).WaitAsync(deadline.Token);
            foreach (var task in new[] { first, second, same }) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(2, count);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "remote-assets", "playable")));
            var next = await cache.GetAsync(new string('c', 64), ".mp4", null,
                (path, token) => File.WriteAllBytesAsync(path, new byte[8], token), deadline.Token);
            Assert.True(File.Exists(next));
        }
        finally
        {
            deadline.Cancel();
            try { await Task.WhenAll(first, second, same); } catch { }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PreviewKeysWithOldStripeCollisionRunIndependently()
    {
        var hot = "hot";
        var stripe = (hot.GetHashCode(StringComparison.Ordinal) & int.MaxValue) % 32;
        var cold = Enumerable.Range(0, 10000).Select(i => "cold" + i).First(key => (key.GetHashCode(StringComparison.Ordinal) & int.MaxValue) % 32 == stripe);
        var cache = new MediaPreviewCache();
        await cache.GetAsync(hot, _ => Task.FromResult(new byte[] { 1 }), CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var slow = cache.GetAsync(cold, async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); return new byte[] { 2 }; }, deadline.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            Assert.Equal(new byte[] { 1 }, await cache.GetAsync(hot, _ => throw new InvalidOperationException(), deadline.Token).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(slow.IsCompleted);
        }
        finally { release.TrySetResult(); await slow; }
    }

    [Fact]
    public async Task IfRangeMismatch_ReturnsCompleteRepresentationDespiteReadAheadLimit()
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "if-range.mp4");
        var content = Enumerable.Range(0, 17).Select(value => (byte)value).ToArray();
        await File.WriteAllBytesAsync(path, content);
        var video = new VideoRepository(fixture.Db).Upsert(fixture.SourceId, path);
        await using var agent = await TestAgent.StartAsync(fixture);
        using var client = CreateClient(fixture);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/gateway/v1/assets/videos/{video.Id}");
        request.Headers.Add("Range", "bytes=0-3");
        request.Headers.Add("If-Range", "\"older-version\"");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(content, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(content.Length, agent.BytesRead);
    }

    [Fact]
    public async Task LegacyAgent_HeadDoesNotRequestOriginal_AndReportsDownloadFallback()
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "legacy-large.mp4");
        await using (var file = File.Create(path)) file.SetLength(80L * 1024 * 1024);
        var video = new VideoRepository(fixture.Db).Upsert(fixture.SourceId, path);
        await using var agent = await TestAgent.StartAsync(fixture, binary: false);
        using var gateway = new HttpIndexGateway(fixture.BaseUrl, "picer-test-token", fixture.SpkiPin);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var info = await gateway.GetMediaInfoAsync(video.Id, true, deadline.Token);
        Assert.False(info.SupportsStreaming);
        Assert.Equal(0, agent.OriginalRequests);
        Assert.Equal(0, agent.BytesRead);
    }

    [Fact]
    public async Task RealAgentChannel_LargeFileSeeksWithoutFullTransfer_AndClosesSource()
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "large.mp4");
        await using (var file = File.Create(path))
        {
            file.SetLength(80L * 1024 * 1024);
            await file.WriteAsync(new byte[] { 1, 2, 3, 4 });
            file.Position = file.Length - 4;
            await file.WriteAsync(new byte[] { 5, 6, 7, 8 });
        }
        var video = new VideoRepository(fixture.Db).Upsert(fixture.SourceId, path);
        await using var agent = await TestAgent.StartAsync(fixture);
        using var client = CreateClient(fixture);
        string etag;
        using (var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"api/gateway/v1/assets/videos/{video.Id}")))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            etag = head.Headers.ETag!.ToString();
            Assert.StartsWith("\"lease-", etag);
            Assert.Equal(80L * 1024 * 1024, head.Content.Headers.ContentLength);
            Assert.Equal("1", head.Headers.GetValues("X-Picer-Media-Streaming").Single());
            Assert.Equal(0, agent.BytesRead);
        }
        foreach (var (range, expected) in new[] { ("bytes=0-3", new byte[] { 1, 2, 3, 4 }), ("bytes=-4", new byte[] { 5, 6, 7, 8 }) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"api/gateway/v1/assets/videos/{video.Id}");
            request.Headers.Add("Range", range);
            request.Headers.Add("If-Match", etag);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync());
        }
        Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None));
        using (var gateway = new HttpIndexGateway(fixture.BaseUrl, "picer-test-token", fixture.SpkiPin))
            await gateway.ManageMediaLeaseAsync(etag, true);
        await agent.WaitForIdleAsync();
        // The final byte counter is published by the sender after the client receives the range.
        Assert.Equal(8, agent.BytesRead);
        agent.Release(etag);
        using var writable = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
        Assert.Equal(80L * 1024 * 1024, writable.Length);
    }

    [Fact]
    public async Task GatewayRanges_RejectExpiredLease_AndReleaseSourceOnDispose()
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "range.mp4");
        await File.WriteAllBytesAsync(path, new byte[2 * MediaWire.BlockSize]);
        var video = new VideoRepository(fixture.Db).Upsert(fixture.SourceId, path);
        await using var agent = await TestAgent.StartAsync(fixture);
        using var gateway = new HttpIndexGateway(fixture.BaseUrl, "picer-test-token", fixture.SpkiPin);
        var info = await gateway.GetMediaInfoAsync(video.Id, true);
        Assert.True(info.SupportsStreaming);
        await using (var reader = new ParallelMediaReader(gateway, video.Id, true, info, 4))
        {
            Assert.Equal(MediaWire.BlockSize, (await reader.ReadBlockAsync(1, CancellationToken.None)).Length);
            agent.Release(info.ETag);
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadBlockAsync(0, CancellationToken.None));
        }
        await agent.WaitForIdleAsync();
        using var writable = File.OpenWrite(path);
    }

    [Fact]
    public async Task PlayableCache_FailedPurgeDoesNotPoisonNextDownload()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new PlayableMediaCache(Path.Combine(root, "remote-assets", "playable"), 1024);
            var file = await cache.GetAsync(new string('a', 64), ".mp4", null, (p, ct) => File.WriteAllBytesAsync(p, new byte[8], ct), CancellationToken.None);
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Throws<IOException>(() => PlayableMediaCache.Purge(root));
            var next = await cache.GetAsync(new string('b', 64), ".mp4", null, (p, ct) => File.WriteAllBytesAsync(p, new byte[8], ct), CancellationToken.None);
            Assert.True(File.Exists(next));
            PlayableMediaCache.Purge(root);
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(next)!));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ReadLease_RejectsReleasedVersionAndOtherPath_AndCannotReopenAfterDispose()
    {
        var path = Path.GetTempFileName();
        try
        {
            var pool = new MediaReadLeasePool();
            string tag;
            using (var lease = pool.Acquire(path))
            {
                tag = lease.ETag;
                Assert.Throws<MediaSourceChangedException>(() => pool.Acquire(path + ".other", tag));
                pool.Release(tag);
                Assert.Throws<MediaSourceChangedException>(() => pool.Acquire(path, tag));
                Assert.Throws<IOException>(() => File.OpenWrite(path));
            }
            using (File.OpenWrite(path)) { }
            pool.Dispose();
            Assert.Throws<ObjectDisposedException>(() => pool.Acquire(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SourceThumbnail_TransfersOnlyResizedPixels_AndCoalescesRequests(bool persistentPreview)
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "large-image.bmp");
        using (var image = new RasterImage(3000, 2000, new RgbPixel(20, 30, 50))) image.SaveAsPng(path);
        var record = new Picer.Core.Models.ImageRecord { SourceId = fixture.SourceId, Path = @"Z:\remote-test\large-image.bmp", FileSize = new FileInfo(path).Length, ModifiedUtc = DateTime.UtcNow, Width = 3000, Height = 2000 };
        fixture.Db.UpsertImage(record);
        var id = fixture.Db.GetImages(fixture.SourceId).Single(item => item.Path == record.Path).Id;
        // persistentPreview=false models a resident program built before media.preview.v1: the
        // service must fall back to the preview media channel instead of waiting for a reply.
        await using var agent = await TestAgent.StartAsync(fixture, persistentPreview: persistentPreview);
        using var client = CreateClient(fixture);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.GetByteArrayAsync($"api/gateway/v1/thumbs/{id}")));
        foreach (var bytes in results)
        {
            using var input = new MemoryStream(bytes);
            using var image = RasterImage.Load(input);
            Assert.InRange(image.Width, 1, 256); Assert.InRange(image.Height, 1, 256);
        }
        if (persistentPreview)
        {
            Assert.Equal(1, agent.PreviewRequests); Assert.Equal(0, agent.MediaConnections);
        }
        else
        {
            Assert.Equal(0, agent.PreviewRequests); Assert.Equal(1, agent.MediaConnections);
        }
        Assert.InRange(agent.BytesRead, 1, 64 * 1024);
    }

    [Fact]
    public async Task ParallelDownload_RespectsBound_ReusesBlocks_AndRejectsChangedVersion()
    {
        var gateway = new FakeRangeGateway();
        var info = await gateway.GetMediaInfoAsync(1, true);
        var reader = new ParallelMediaReader(gateway, 1, true, info, 4);
        using var output = new MemoryStream();
        await reader.CopyRangeAsync(output, MediaWire.BlockSize - 2, 8, CancellationToken.None);
        var requests = gateway.Requests;
        using var repeat = new MemoryStream();
        await reader.CopyRangeAsync(repeat, MediaWire.BlockSize - 2, 8, CancellationToken.None);
        Assert.Equal(requests, gateway.Requests);
        Assert.Equal(output.ToArray(), repeat.ToArray());
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        try
        {
            await reader.DownloadAsync(path, CancellationToken.None);
            Assert.Equal(info.Length, new FileInfo(path).Length);
            Assert.InRange(gateway.Peak, 2, 4);
            gateway.Changed = true;
            var fresh = new ParallelMediaReader(gateway, 1, true, info);
            await Assert.ThrowsAsync<InvalidDataException>(() => fresh.ReadBlockAsync(0, CancellationToken.None));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FaceThumbnail_ReusesCropAndInvalidatesOnBoxChange(bool remote, bool facePreview)
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "face-cache.png");
        using (var image = new RasterImage(200, 200, new RgbPixel(20, 30, 50))) image.SaveAsPng(path);
        await using var agent = remote ? await TestAgent.StartAsync(fixture.Root, fixture.BaseUrl, fixture.SpkiPin,
            facePreview: facePreview) : null;
        var indexedPath = remote ? Path.Combine(fixture.Root, "remote", "face-cache.png") : path;
        var imageRecord = new Picer.Core.Models.ImageRecord
        {
            SourceId = fixture.SourceId, Path = indexedPath, FileSize = new FileInfo(path).Length,
            ModifiedUtc = File.GetLastWriteTimeUtc(path), Width = 200, Height = 200
        };
        fixture.Db.UpsertImage(imageRecord);
        var id = fixture.Db.GetImages(fixture.SourceId).Single(item => item.Path == indexedPath).Id;
        var face = new Picer.Core.Gateway.GatewayDetectedFace(100, id, "test-face", 0, 0, 0, .4, .4, .99,
            null, new byte[4], DateTime.UtcNow.ToString("O"));
        fixture.Db.UpsertMirroredFace(face);
        using var client = CreateClient(fixture);
        const string endpoint = "api/gateway/v1/face-thumbs/100";

        var first = await client.GetByteArrayAsync(endpoint);
        using (var decoded = RasterImage.Load(new MemoryStream(first))) Assert.Equal(160, decoded.Width);
        // Change the fixture pixels without changing its indexed version. A cache
        // hit retains the first crop, then a changed box forces another read.
        using (var image = new RasterImage(200, 200, new RgbPixel(200, 160, 30))) image.SaveAsPng(path);
        Assert.Equal(first, await client.GetByteArrayAsync(endpoint));
        if (remote)
        {
            Assert.Equal(1, agent!.PreviewRequests);
            Assert.Equal(facePreview, agent.ReceivedFace);
            return;
        }
        fixture.Db.UpsertMirroredFace(face with { BoxX = .5 });
        Assert.False(first.SequenceEqual(await client.GetByteArrayAsync(endpoint)));
    }

    [Fact]
    public async Task FaceCacheSurvivesRestartWithoutCachingMissingCropsAndPurgesByImage()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            byte[] jpeg = [0xff, 0xd8, 1, 2, 3, 4, 0xff, 0xd9];
            using (var cache = new Picer.Core.Thumbnails.ThumbnailService(root.FullName, cipher: new Picer.Core.Security.MediaFileCipher(key)))
            {
                Assert.Null(await cache.GetOptionalAgentThumbnailAsync(7, "face-a", _ => Task.FromResult<byte[]?>(null), default));
                Assert.Empty(root.GetFiles());
                await cache.GetOptionalAgentThumbnailAsync(7, "face-a", _ => Task.FromResult<byte[]?>(jpeg), default);
                Assert.False(File.ReadAllBytes(root.GetFiles().Single().FullName).SequenceEqual(jpeg));
            }
            using var restarted = new Picer.Core.Thumbnails.ThumbnailService(root.FullName, cipher: new Picer.Core.Security.MediaFileCipher(key));
            Assert.Equal(jpeg, await restarted.GetOptionalAgentThumbnailAsync(7, "face-a", _ => throw new InvalidOperationException(), default));
            Assert.Null(await restarted.GetOptionalAgentThumbnailAsync(7, "face-b", _ => Task.FromResult<byte[]?>(null), default));
            restarted.Delete(7);
            Assert.Empty(root.GetFiles());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PreviewCache_EvictsOldBlocksWithinCapacity()
    {
        var cache = new MediaPreviewCache(2 * MediaWire.BlockSize);
        var calls = 0;
        Task<byte[]> Make(CancellationToken _) { calls++; return Task.FromResult(new byte[MediaWire.BlockSize]); }
        foreach (var key in new[] { "one", "two", "three", "one" }) await cache.GetAsync(key, Make, CancellationToken.None);
        Assert.Equal(4, calls);
        await cache.GetAsync("three", Make, CancellationToken.None);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaturatedOriginalReaders_LeavePreviewChannelAvailable(bool persistentPreview)
    {
        using var fixture = new GatewayServiceFixture();
        var path = Path.Combine(fixture.Root, "busy.mp4");
        using (var file = File.Create(path)) file.SetLength(80L * 1024 * 1024);
        var video = new VideoRepository(fixture.Db).Upsert(fixture.SourceId, path);
        var record = new Picer.Core.Models.ImageRecord { SourceId = fixture.SourceId, Path = @"Z:\remote-test\img0.png", FileSize = 10, ModifiedUtc = DateTime.UtcNow };
        fixture.Db.UpsertImage(record);
        var id = fixture.Db.GetImages(fixture.SourceId).Single(item => item.Path == record.Path).Id;
        await using var agent = await TestAgent.StartAsync(fixture, persistentPreview: persistentPreview);
        using var client = CreateClient(fixture);
        var responses = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 4; i++) responses.Add(await client.GetAsync($"api/gateway/v1/assets/videos/{video.Id}", HttpCompletionOption.ResponseHeadersRead));
            var bytes = await client.GetByteArrayAsync($"api/gateway/v1/thumbs/{id}").WaitAsync(TimeSpan.FromSeconds(20));
            using var input = new MemoryStream(bytes);
            using var image = RasterImage.Load(input);
            Assert.Equal(2, image.Width);
        }
        finally { foreach (var response in responses) response.Dispose(); }
        // A current agent answers on its resident control socket while every original slot is busy;
        // an older one is served by the separate preview media channel, which the originals never occupy.
        Assert.Equal(4 + (persistentPreview ? 0 : 1), agent.MediaConnections);
        Assert.Equal(persistentPreview ? 1 : 0, agent.PreviewRequests);
        await agent.WaitForIdleAsync();
    }

    [Fact]
    public async Task PreviewClear_PreventsInflightPublication()
    {
        var cache = new MediaPreviewCache(1024);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = cache.GetAsync("image", async _ => { entered.SetResult(); await release.Task; return new byte[5]; }, CancellationToken.None);
        await entered.Task; cache.Clear(); release.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData(VideoPlaybackMode.Automatic, VideoPlayerKind.Unknown, true, true, false)]
    [InlineData(VideoPlaybackMode.Automatic, VideoPlayerKind.Vlc, true, true, true)]
    [InlineData(VideoPlaybackMode.PreferStreaming, VideoPlayerKind.Unknown, true, true, true)]
    [InlineData(VideoPlaybackMode.PreferStreaming, VideoPlayerKind.Mpv, false, true, false)]
    [InlineData(VideoPlaybackMode.Download, VideoPlayerKind.Vlc, true, true, false)]
    public void PlayerPolicy_FallsBackConservatively(VideoPlaybackMode mode, VideoPlayerKind player, bool service, bool executable, bool expected) =>
        Assert.Equal(expected, VideoPlayerPolicy.ShouldStream(mode, player, service, executable));

    [Fact]
    public void StreamingPlayersUseNativeBufferTargets()
    {
        Assert.Equal(["--network-caching=3000"], VideoPlayerPolicy.StreamingBufferArguments(VideoPlayerKind.Vlc, 0));
        Assert.Equal(["--network-caching=5000"], VideoPlayerPolicy.StreamingBufferArguments(VideoPlayerKind.Vlc, 5));
        Assert.Equal(["--cache=yes", "--cache-pause=yes", "--cache-pause-initial=yes",
            "--cache-pause-wait=5", "--cache-secs=5"], VideoPlayerPolicy.StreamingBufferArguments(VideoPlayerKind.Mpv, 5));
        Assert.Empty(VideoPlayerPolicy.StreamingBufferArguments(VideoPlayerKind.Unknown, 3));
    }

    private static HttpClient CreateClient(GatewayServiceFixture fixture)
    {
        var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate is not null && HttpIndexGateway.ComputeSpkiPin(certificate).SequenceEqual(fixture.SpkiPin) }) { BaseAddress = new Uri(fixture.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", "picer-test-token");
        return client;
    }

    private sealed class FakeRangeGateway : IRangeMediaGateway
    {
        private int _active;
        public int Active => Volatile.Read(ref _active);
        public long SourceBytes;
        public Func<CancellationToken, Task>? BeforeRead;
        public int Peak, Requests;
        public bool Changed;
        public Task<RemoteMediaInfo> GetMediaInfoAsync(long id, bool video, CancellationToken token = default) => Task.FromResult(new RemoteMediaInfo(8L * MediaWire.BlockSize, "\"version1\"", "video/mp4", true));
        public async Task<Stream> OpenMediaRangeAsync(long id, bool video, RemoteMediaInfo expected, long offset, int count, CancellationToken token = default)
        {
            if (Changed) throw new InvalidDataException("changed");
            Interlocked.Increment(ref Requests);
            Interlocked.Add(ref SourceBytes, count);
            var active = Interlocked.Increment(ref _active);
            int peak; do { peak = Peak; } while (active > peak && Interlocked.CompareExchange(ref Peak, active, peak) != peak);
            try
            {
                if (BeforeRead is not null) await BeforeRead(token);
                else await Task.Delay(25, token);
                var bytes = new byte[count]; Array.Fill(bytes, (byte)(offset / MediaWire.BlockSize));
                return new MemoryStream(bytes);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    internal sealed class TestAgent(string root, string baseUrl, byte[] pin) : IAsyncDisposable
    {
        private readonly ClientWebSocket _control = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _requests = [];
        private readonly MediaReadLeasePool _leases = new();
        public void Release(string tag) => _leases.Release(tag);
        private Task? _loop;
        private long _bytes;
        private int _connections, _active;
        public long BytesRead => Interlocked.Read(ref _bytes);
        public int MediaConnections => _connections;
        public int OriginalRequests;
        public bool StallMedia;
        public int PreviewRequests => _previews;
        public bool ReceivedFace { get; private set; }
        private int _previews;
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        /// <param name="persistentPreview">Advertise and answer <c>media.preview.v1</c> like the shipped agent.
        /// <c>false</c> models a resident program built before that protocol.</param>
        public static Task<TestAgent> StartAsync(GatewayServiceFixture fixture, bool binary = true, bool reuse = true, bool analysis = true,
            bool persistentPreview = true) => StartAsync(fixture.Root, fixture.BaseUrl, fixture.SpkiPin, binary, reuse, analysis, persistentPreview);

        public static async Task<TestAgent> StartAsync(string root, string baseUrl, byte[] pin, bool binary = true, bool reuse = true,
            bool analysis = true, bool persistentPreview = true, bool facePreview = false)
        {
            var agent = new TestAgent(root, baseUrl, pin);
            agent.Configure(agent._control);
            await agent._control.ConnectAsync(agent.Endpoint("api/agent/v1/connect"), agent._stop.Token);
            var capabilities = new List<string>();
            if (binary) capabilities.Add(MediaWire.Capability);
            if (binary && reuse) capabilities.Add(MediaWire.ReuseCapability);
            if (binary && analysis) capabilities.Add(MediaWire.AnalysisInputCapability);
            if (binary && persistentPreview) capabilities.Add(MediaWire.PreviewCapability);
            if (facePreview) capabilities.Add(MediaWire.FacePreviewCapability);
            await MediaWire.SendJsonAsync(agent._control, new { type = "agent.register", agentId = "binary-test", capabilities }, agent._stop.Token);
            await MediaWire.ReceiveJsonAsync<JsonElement>(agent._control, agent._stop.Token);
            agent._loop = agent.LoopAsync(); return agent;
        }
        private Uri Endpoint(string path) => new(new UriBuilder(baseUrl) { Scheme = "wss" }.Uri, path);
        private void Configure(ClientWebSocket socket)
        {
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) => MediaAgentSettings.MatchesCertificate(certificate, pin);
            socket.Options.SetRequestHeader("Authorization", "Bearer picer-test-token");
        }
        private async Task LoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var request = await MediaWire.ReceiveJsonAsync<JsonElement>(_control, _stop.Token);
                    switch (request.GetProperty("type").GetString())
                    {
                        case "asset.open": Interlocked.Increment(ref OriginalRequests); break;
                        case "media.open": _requests.Add(ServeAsync(request)); break;
                        case "media.preview": _requests.Add(ServePreviewAsync(request)); break;
                        case "media.release": _leases.Release(request.GetProperty("etag").GetString()!); break;
                        case "media.keepalive": _leases.Touch(request.GetProperty("etag").GetString()!); break;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException) { }
        }
        private async Task ServeAsync(JsonElement request)
        {
            Interlocked.Increment(ref _connections); Interlocked.Increment(ref _active);
            using var socket = new ClientWebSocket(); Configure(socket);
            try
            {
                await socket.ConnectAsync(Endpoint("api/agent/v1/media/" + request.GetProperty("requestId").GetString()), _stop.Token);
                if (StallMedia) await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                long last = 0;
                var requestedPath = request.GetProperty("path").GetString()!;
                if (!File.Exists(requestedPath)) requestedPath = Path.Combine(root, Path.GetFileName(requestedPath));
                var contentType = Path.GetExtension(requestedPath).Equals(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "video/mp4";
                await MediaFileSession.ServeAsync(socket, requestedPath, [root], request.GetProperty("previewSize").GetInt32(), contentType, new MediaPreviewCache(), metrics =>
                {
                    var total = long.Parse(metrics.Split(';')[0].Split('=')[1]);
                    Interlocked.Add(ref _bytes, total - last); last = total;
                }, _stop.Token, _leases, request.GetProperty("expectedETag").GetString(), request.GetProperty("keepLease").GetBoolean(),
                    request.TryGetProperty("sourceFingerprint", out var fingerprint) && fingerprint.ValueKind == JsonValueKind.Object
                        ? fingerprint.Deserialize<MediaWire.SourceFingerprint>() : null);
            }
            catch (MediaSourceChangedException)
            {
                await MediaWire.SendJsonAsync(socket, new MediaWire.Metadata(0, "", "", "media_source_changed"), _stop.Token);
            }
            catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException) { }
            finally { Interlocked.Decrement(ref _active); }
        }
        // Mirrors the shipped agent: the preview is answered on the resident control socket, so no
        // media connection is opened and only the resized image crosses the wire. Failures are
        // reported with an error response so the service can fall back instead of waiting.
        private async Task ServePreviewAsync(JsonElement request)
        {
            var requestId = request.GetProperty("requestId").GetString();
            Interlocked.Increment(ref _previews);
            try
            {
                var requestedPath = request.GetProperty("path").GetString()!;
                if (!File.Exists(requestedPath)) requestedPath = Path.Combine(root, Path.GetFileName(requestedPath));
                using var input = File.OpenRead(requestedPath);
                Interlocked.Add(ref _bytes, input.Length);
                using var image = RasterImage.Load(input);
                var size = request.GetProperty("size").GetInt32();
                if (image.Width > size || image.Height > size) image.ResizeToFit(size, size);
                using var output = new MemoryStream();
                image.SaveAsJpeg(output);
                output.Position = 0;
                ReceivedFace = request.TryGetProperty("face", out var box) && box.ValueKind == JsonValueKind.Object;
                using var crop = ReceivedFace ? Picer.Core.Vision.FaceThumbnailCropper.Crop(output,
                    box.Deserialize<Picer.Core.Vision.NormalizedFaceBox>(Picer.Core.Identity.DeviceAuthorization.Json)!) : null;
                await SendControlAsync(new { type = "media.preview.response", requestId, contentType = "image/jpeg", contentBase64 = Convert.ToBase64String((crop ?? output).ToArray()) });
            }
            catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException
                or KeyNotFoundException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {
                try { await SendControlAsync(new { type = "media.preview.response", requestId, error = exception.Message }); }
                catch (Exception sendFailure) when (sendFailure is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
        private async Task SendControlAsync(object value)
        {
            await _sendGate.WaitAsync(_stop.Token);
            try { await MediaWire.SendJsonAsync(_control, value, _stop.Token); }
            finally { _sendGate.Release(); }
        }
        public async Task WaitForIdleAsync()
        {
            var deadline = Stopwatch.StartNew();
            while (Volatile.Read(ref _active) > 0 && deadline.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
            Assert.Equal(0, _active);
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel(); _control.Abort();
            if (_loop is not null) await _loop;
            await Task.WhenAll(_requests);
            _leases.Dispose();
            _control.Dispose(); _stop.Dispose(); _sendGate.Dispose();
        }
    }
}
