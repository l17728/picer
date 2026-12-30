using System.IO;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Windows.Threading;
using Picer.App;
using Picer.App.ViewModels;
using Picer.Core.Data;
using Picer.Core.Gateway;
using Picer.Core.People;
using Picer.Core.Vision;

namespace Picer.E2E;

public sealed class PeopleThumbnailLifecycleTests
{
    private static readonly byte[] SampleImage = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1sAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, false, true)]
    public void ThumbnailLoaderSurvivesCategoryChangesAndRespectsThePrefetchWindow(bool remote, bool prefetch, bool scroll = false)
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
                        stage = "验证停滚后两屏预取";
                        foreach (var id in Enumerable.Range(1, 9))
                            viewModel.DisplayedFaces.Add(new(new(id, id, "unavailable-source.jpg", null, 0,
                                new NormalizedFaceBox(0, 0, 1, 1), 1)));
                        viewModel.ScheduleDisplayedFaceThumbnails([0, 1], prefetchLastIndex: 5);
                        var deadline = DateTime.UtcNow.AddSeconds(8);
                        while (!viewModel.DisplayedFaces.Take(6).All(face => face.HasThumbnail) && DateTime.UtcNow < deadline)
                            await Task.Delay(20);
                        Assert.All(viewModel.DisplayedFaces.Take(6), face => Assert.True(face.HasThumbnail));
                        Assert.Equal(new long[] { 1, 2 }, gateway!.Requested.Take(2).Order().ToArray());
                        Assert.Equal(new long[] { 3, 4, 5, 6 }, gateway.Requested.Skip(2).ToArray());

                        viewModel.ScheduleDisplayedFaceThumbnails([2, 3], prefetchLastIndex: 7);
                        viewModel.SetDisplayedFacePageActive(false);
                        await Task.Delay(450);
                        Assert.Equal(6, gateway.Requested.Count);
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
