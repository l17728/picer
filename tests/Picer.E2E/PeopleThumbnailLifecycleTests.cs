using System.IO;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Windows.Threading;
using Picer.App;
using Picer.App.ViewModels;
using Picer.App.Services;
using Picer.Core.Data;
using Picer.Core.Gateway;
using Picer.Core.Models;
using Picer.Core.People;
using Picer.Core.Vision;

namespace Picer.E2E;

public sealed class PeopleThumbnailLifecycleTests
{
    private static readonly byte[] SampleImage = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1sAAAAASUVORK5CYII=");

    private static ImageRecord FaceCacheRecord(UnassignedFaceRecord face) =>
        RemoteThumbnailCache.DerivedRecord("face-v1",
            System.Text.Json.JsonSerializer.Serialize(new { face.FaceId, face.ImageId, face.Ordinal, face.Box }));

    [Fact]
    public void ReversingScrollPrioritizesNearestEarlierRowsAndClampsAtEdges()
    {
        var plan = new ThumbnailLookahead();
        plan.Observe(6, 2);
        Assert.Equal(new[] { 8, 9 }, plan.Ahead(6, 7, 10, 5));
        plan.Observe(3, 2);
        Assert.True(plan.Reverse);
        Assert.Equal(new[] { 2, 1, 0 }, plan.Ahead(3, 4, 10, 5));
        plan.Observe(-1, 0);
        Assert.False(plan.Reverse);
    }

    [Fact]
    public void LocalCropIsProtectedAndClearFencesLateWriters()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var cache = new Picer.MediaAgent.PersistentPreviewCache(root.FullName);
            cache.PutFace("first", SampleImage, cache.Generation);
            Assert.False(File.ReadAllBytes(root.GetFiles("*.face").Single().FullName).SequenceEqual(SampleImage));
            var reopened = new Picer.MediaAgent.PersistentPreviewCache(root.FullName);
            Assert.Equal(SampleImage, reopened.TryGetFace("first"));
            Assert.Null(reopened.TryGetFace("different box"));
            var generation = reopened.Generation;
            reopened.ClearFaces();
            reopened.PutFace("first", SampleImage, generation);
            Assert.Null(reopened.TryGetFace("first"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DecodedBitmapReusedOnlyWithinLiveCacheEntry()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var cache = new RemoteThumbnailCache(root.FullName);
            var record = RemoteThumbnailCache.DerivedRecord("face", "one");
            var calls = 0;
            Task<Stream?> Open(CancellationToken token)
            {
                calls++;
                return Task.FromResult<Stream?>(new MemoryStream(SampleImage));
            }
            var first = await ThumbnailBitmapLoader.LoadRemoteAsync(cache, record, Open, default);
            Assert.NotNull(first);
            var again = await ThumbnailBitmapLoader.LoadRemoteAsync(cache, record, Open, default);
            if (!ThumbnailLookahead.MemoryBusy) Assert.Same(first, again);
            cache.Invalidate(record);
            var reloaded = await ThumbnailBitmapLoader.LoadRemoteAsync(cache, record, Open, default);
            Assert.NotSame(first, reloaded);
            Assert.Equal(2, calls);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, false, true)]
    public void ThumbnailLoaderSurvivesCategoryChangesAndWarmsTheActiveResultSet(bool remote, bool prefetch, bool scroll = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-people-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        var stage = "启动";
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    using var database = new PicerDatabase(Path.Combine(root, "index.db"));
                    stage = "数据库已打开";
                    var repository = new VisionAnalysisRepository(database);
                    var people = new PeopleService(database);
                    var thumbnails = new FaceThumbnailService(Path.Combine(root, "thumbs"));
                    using var content = new MemoryStream(SampleImage);
                    var path = remote ? null : await thumbnails.StoreAsync(123, content);
                    using var cache = new RemoteThumbnailCache(Path.Combine(root, "remote-thumbs"));
                    var gateway = remote ? new RecoveringThumbnailGateway(failFirst: !prefetch) : null;
                    stage = "缩略图已缓存";
                    using var viewModel = new PeopleViewModel(database, people, repository, null, thumbnails,
                        new FaceSuggestionEngine(repository, people), new UnknownFaceClusterer(repository), null, gateway,
                        new ClientServices { ServiceMode = remote, RemoteThumbnails = cache });
                    if (scroll)
                    {
                        foreach (var id in Enumerable.Range(1, 8))
                            viewModel.DisplayedFaces.Add(new(new(id, id, "unavailable-source.jpg", null, 0,
                                new NormalizedFaceBox(0, 0, 1, 1), 1)));
                        gateway!.Scroll = true;
                        viewModel.ScheduleDisplayedFaceThumbnails([0, 1, 2, 3, 4, 5, 6]);
                        await WaitForAsync(() => viewModel.DisplayedFaces[6].HasThumbnail);
                        Assert.True(viewModel.DisplayedFaces[0].IsThumbnailLoading);
                        viewModel.ScheduleDisplayedFaceThumbnails([0, 1, 2]);
                        await WaitForAsync(() => viewModel.DisplayedFaces[1].HasThumbnail);
                        Assert.Equal(2, gateway.Requested.Count(id => id == 2));
                        viewModel.ScheduleDisplayedFaceThumbnails([7]);
                        await WaitForAsync(() => viewModel.DisplayedFaces[7].HasThumbnail);
                        viewModel.ScheduleDisplayedFaceThumbnails([0, 1, 2]);
                        await WaitForAsync(() => viewModel.DisplayedFaces.Take(3).All(face => face.HasThumbnail));
                        Assert.Equal(2, gateway.Requested.Count(id => id == 1));
                        Assert.Equal(2, gateway.Requested.Count(id => id == 3));
                        return;

                        static async Task WaitForAsync(Func<bool> ready)
                        {
                            var deadline = DateTime.UtcNow.AddSeconds(8);
                            while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(20);
                            Assert.True(ready());
                        }
                    }
                    if (prefetch)
                    {
                        stage = "验证窗口内持续预取当前结果集";
                        var records = Enumerable.Range(1, 9)
                            .Select(id => new UnassignedFaceRecord(id, id, "unavailable-source.jpg", null, 0,
                                new NormalizedFaceBox(0, 0, 1, 1), 1))
                            .ToArray();
                        foreach (var record in records) viewModel.DisplayedFaces.Add(new(record));
                        viewModel.ScheduleDisplayedFaceThumbnails([0, 1]);
                        var deadline = DateTime.UtcNow.AddSeconds(24);
                        var cacheRecords = records.Select(FaceCacheRecord).ToArray();
                        while ((!records.All(record => cache.TryGet(FaceCacheRecord(record)) is not null)
                            || gateway!.Requested.Count < records.Length) && DateTime.UtcNow < deadline)
                            await Task.Delay(20);
                        Assert.All(cacheRecords, record => Assert.NotNull(cache.TryGet(record)));
                        Assert.Equal(Enumerable.Range(1, 9).Select(id => (long)id), gateway!.Requested.Order());
                        viewModel.ScheduleDisplayedFaceThumbnails(Enumerable.Range(0, records.Length));
                        deadline = DateTime.UtcNow.AddSeconds(8);
                        while (!viewModel.DisplayedFaces.All(face => face.HasThumbnail) && DateTime.UtcNow < deadline)
                            await Task.Delay(20);
                        Assert.All(viewModel.DisplayedFaces, face => Assert.True(face.HasThumbnail));
                        viewModel.SetDisplayedFacePageActive(false);
                        await Task.Delay(450);
                        Assert.Equal(9, gateway.Requested.Count);
                        return;
                    }

                    for (var iteration = 0; iteration < 3; iteration++)
                    {
                        stage = $"切换分类 {iteration + 1}";
                        if (remote) viewModel.DisplayedFaces.Clear();
                        else await viewModel.ShowIgnoredFacesCommand.ExecuteAsync(null);
                        stage = $"加载缩略图 {iteration + 1}";
                        var face = new UnassignedFaceViewModel(new(123, 1, "unavailable-source.jpg", null, 0,
                            new NormalizedFaceBox(0, 0, 1, 1), 1));
                        stage = $"添加人脸 {iteration + 1}";
                        viewModel.DisplayedFaces.Add(face);
                        stage = $"安排缩略图 {iteration + 1}";
                        viewModel.ScheduleDisplayedFaceThumbnails([0]);
                        stage = $"等待缩略图 {iteration + 1}";
                        var deadline = DateTime.UtcNow.AddSeconds(6);
                        while (!face.HasThumbnail && DateTime.UtcNow < deadline) await Task.Delay(20);
                        stage = $"校验缩略图 {iteration + 1}";
                        Assert.True(face.HasThumbnail);
                        if (!remote) Assert.Equal(path, face.FaceThumbnailPath);
                    }
                    if (gateway is not null) Assert.Equal(2, gateway.Requested.Count);
                }
                catch (Exception exception) { failure = exception; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"分类切换后测试线程未结束：{stage}");
        try { Assert.Null(failure); }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private sealed class RecoveringThumbnailGateway(bool failFirst) : IMediaAssetGateway
    {
        private int _requests;
        public bool Scroll { get; set; }
        public ConcurrentQueue<long> Requested { get; } = new();

        public Task<Stream?> OpenFaceThumbnailAsync(long faceId, string? agentId = null, CancellationToken cancellationToken = default)
        {
            Requested.Enqueue(faceId);
            if (Scroll)
            {
                if (Requested.Count(id => id == faceId) == 1)
                {
                    if (faceId == 1) return BlockAsync(cancellationToken);
                    if (faceId is 2 or 3) return Task.FromException<Stream?>(new HttpRequestException("test", null,
                        faceId == 2 ? System.Net.HttpStatusCode.Unauthorized : System.Net.HttpStatusCode.Forbidden));
                }
                return Task.FromResult<Stream?>(new MemoryStream(SampleImage));
            }
            return Interlocked.Increment(ref _requests) == 1 && failFirst ? Task.FromException<Stream?>(new HttpRequestException())
                : Task.FromResult<Stream?>(new MemoryStream(SampleImage));
        }

        private static async Task<Stream?> BlockAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return null;
        }

        public Task<Stream?> OpenVideoThumbnailAsync(long videoId, string? agentId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Stream?> OpenOriginalImageAsync(long imageId, string? agentId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Stream?> OpenOriginalVideoAsync(long videoId, string? agentId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
