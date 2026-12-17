using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Picer.Core.Video;
using Picer.Core.Gateway;
using Picer.Core.Logging;
using Picer.Core.People;
using Picer.App.Infrastructure;

namespace Picer.App.ViewModels;

public partial class VideoViewModel(VideoRepository repository, VideoIndexService index, IVideoMediaProcessor? keyframes,
    IVideoTranscriptionService? transcription = null, VideoFaceTimelineService? faceTimeline = null,
    VideoSummaryService? summaryService = null, PeopleService? peopleService = null, bool remoteMode = false,
    Func<IReadOnlyList<VideoKeyframe>, long, CancellationToken, Task<IReadOnlyList<VideoKeyframe>>>? remoteFrameLoader = null, ClientServices? services = null) : ObservableObject
{
    private readonly ClientServices _services = services ?? new();
    private CancellationTokenSource? _loadCancellation;
    private string? _catalogQuery;
    private CancellationTokenSource? _selectedVideoLoadCancellation;
    private Task _selectedVideoLoad = Task.CompletedTask;
    public ObservableCollection<VideoItemViewModel> Videos { get; } = new();
    public ObservableCollection<VideoKeyframeItemViewModel> Frames { get; } = new();
    public ObservableCollection<VideoFaceItemViewModel> VideoFaces { get; } = new();
    public ObservableCollection<VideoFaceItemViewModel> FilteredVideoFaces { get; } = new();
    public ObservableCollection<VideoFaceGroupViewModel> VideoFaceGroups { get; } = new();
    public ObservableCollection<PersonSummary> VideoPeople { get; } = new();
    private Func<Task>? _identityChanged;
    private Task? _videoFaceThumbnailWorker;
    private long _videoFaceThumbnailRequestTicks;
    private VideoItemViewModel[] _selectedVideos = [];
    private VideoFaceItemViewModel[] _selectedVideoFaces = [];
    private long _videoFaceReviewRevision;
    private bool _writingVideoFaceReview;
    private readonly Dictionary<long, List<VideoFaceReviewUndo>> _videoReviewHistory = [];
    private readonly Dictionary<long, string> _videoNamingUndo = [];
    private readonly Dispatcher _videoDispatcher = Dispatcher.CurrentDispatcher;
    private bool _watchingVideoNaming;
    [ObservableProperty] private VideoItemViewModel? _selectedVideo;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenerateKeyframesCommand))]
    [NotifyCanExecuteChangedFor(nameof(TranscribeCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzePeopleCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenerateSummaryCommand))]
    [NotifyCanExecuteChangedFor(nameof(PurgeIndexCommand))]
    private bool _isBusy;

    partial void OnIsBusyChanged(bool value) =>
        AppLogger.Info($"视频页 IsBusy 变化；value={value}; selectedVideo={SelectedVideo?.Record.Id.ToString() ?? "none"}");
    [ObservableProperty] private string _statusText = keyframes is not null
        ? "就绪"
        : remoteMode ? "远程关键帧由索引服务提供" : "FFmpeg尚未就绪";
    [ObservableProperty] private string _transcriptText = "尚未转写";
    [ObservableProperty] private string _peopleTimelineText = "尚未分析视频人物";
    [ObservableProperty] private VideoFaceItemViewModel? _selectedVideoFace;
    [ObservableProperty] private VideoFaceGroupViewModel? _selectedVideoFaceGroup;
    [ObservableProperty] private PersonSummary? _selectedVideoPerson;

    [ObservableProperty] private string _summaryText = "尚未生成融合摘要";

    public void SetIdentityChangedCallback(Func<Task> callback) => _identityChanged = callback;

    public async Task LoadAsync(string? query = null)
    {
        _catalogQuery = query;
        _loadCancellation?.Cancel();
        var cancellation = _loadCancellation = new CancellationTokenSource();
        var started = Stopwatch.StartNew();
        try
        {
        if (remoteMode && remoteFrameLoader is null && _services.Gateway is Picer.Core.Gateway.HttpIndexGateway)
        {
            await LoadRemoteCatalogAsync(query, cancellation.Token, started);
            return;
        }
        var rows = await UiWork.ReadSnapshotAsync("Videos.Catalog.Read", repository.Database, connection =>
        {
            var reader = new VideoRepository(connection);
            var faceReviews = reader.GetFaceReviewSummaries();
            var counts = remoteMode ? reader.GetKeyframeCounts() : null;
            return (string.IsNullOrWhiteSpace(query) ? reader.GetAll() : reader.Search(query))
                .Select(video => new VideoItemViewModel(video, counts?.GetValueOrDefault(video.Id) ?? reader.GetKeyframes(video.Id, existingOnly: !remoteMode).Count,
                    faceReviews.GetValueOrDefault(video.Id) ?? new VideoFaceReviewSummary(0, 0, 0, 0, null))).ToArray();
        }, cancellation.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        ApplyCatalog(rows, string.IsNullOrWhiteSpace(query) ? $"共 {rows.Length} 个视频" : $"视频搜索命中 {rows.Length} 个");
        AppLogger.Info($"Video catalog loaded: count={Videos.Count}; remote={remoteMode}; elapsedMs={started.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!cancellation.IsCancellationRequested) StatusText = "视频列表加载失败，请重试；已有内容已保留";
            AppLogger.Error($"Video catalog load failed: remote={remoteMode}; elapsedMs={started.ElapsedMilliseconds}", exception);
        }
    }

    public Task ApplySearchAsync(string? query) => LoadAsync(query);

    [RelayCommand]
    private async Task RefreshCatalogAsync()
    {
        var selected = SelectedVideo;
        await LoadAsync(_catalogQuery);
        if (selected is null || !ReferenceEquals(selected, SelectedVideo)) return;
        _selectedVideoLoadCancellation?.Cancel();
        _selectedVideoLoadCancellation?.Dispose();
        var cancellation = _selectedVideoLoadCancellation = new CancellationTokenSource();
        _selectedVideoLoad = LoadSelectedVideoAsync(selected, cancellation.Token);
        await _selectedVideoLoad;
    }

    private void ApplyCatalog(IReadOnlyList<VideoItemViewModel> rows, string catalogStatus)
    {
        var selected = SelectedVideo;
        var selectedId = selected?.Record.Id;
        var existing = Videos.ToDictionary(video => video.Record.Id);
        var incoming = rows.Select(video => video.Record.Id).ToHashSet();
        for (var index = Videos.Count - 1; index >= 0; index--)
            if (!incoming.Contains(Videos[index].Record.Id)) Videos.RemoveAt(index);

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!existing.TryGetValue(row.Record.Id, out var current))
            {
                Videos.Insert(index, row);
                continue;
            }
            if (index >= Videos.Count || !ReferenceEquals(Videos[index], current))
                Videos.Move(Videos.IndexOf(current), index);
            if (current.Record != row.Record || current.KeyframeCount != row.KeyframeCount || current.FaceReview != row.FaceReview)
                Videos[index] = row;
        }
        var nextSelection = selectedId is { } id ? Videos.FirstOrDefault(video => video.Record.Id == id) : null;
        if (nextSelection is null || !ReferenceEquals(selected, nextSelection)) StatusText = catalogStatus;
        SelectedVideo = nextSelection;
    }

    [RelayCommand(CanExecute = nameof(CanStartOperation))]
    private async Task PurgeIndexAsync()
    {
        var selected = _selectedVideos.Length > 0 ? _selectedVideos : SelectedVideo is null ? [] : new[] { SelectedVideo };
        if (selected.Length == 0) { StatusText = "请先选择视频"; return; }
        var confirmed = _services.ConfirmVideoPurge?.Invoke(selected.Length) ?? (MessageBox.Show(
            $"彻底清除所选 {selected.Length} 个视频的索引、分析记录及应用缓存？原视频文件保留。同一内容仍有其他引用时，共享分析随其他引用保留。",
            "彻底清除视频索引", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        if (!confirmed) return;
        IsBusy = true;
        var completed = 0;
        try
        {
            _selectedVideoLoadCancellation?.Cancel();
            if (_videoFaceThumbnailWorker is not null)
                try { await _videoFaceThumbnailWorker; } catch (OperationCanceledException) { }
            foreach (var video in selected)
            {
                if (_services.PurgeVideo is not null) await _services.PurgeVideo(video.Record, CancellationToken.None);
                else throw new InvalidOperationException("视频清除服务尚未就绪");
                completed++;
                Videos.Remove(video);
            }
            _selectedVideos = [];
            SelectedVideo = null;
            await LoadAsync();
            StatusText = $"已彻底清除 {completed} 个视频索引，原文件已保留";
        }
        catch (Exception exception)
        {
            var remaining = selected.Skip(completed).Select(video => video.Record.Id).ToHashSet();
            await LoadAsync();
            _selectedVideos = Videos.Where(video => remaining.Contains(video.Record.Id)).ToArray();
            SelectedVideo = _selectedVideos.FirstOrDefault();
            StatusText = $"已清除 {completed} 项；剩余项未完成，请检查源主机连接后重试（{exception.GetType().Name}）";
        }
        finally { IsBusy = false; }
    }

    public async Task FocusVideoAsync(long videoId)
    {
        await LoadAsync();
        SelectedVideo = Videos.FirstOrDefault(value => value.Record.Id == videoId);
        if (SelectedVideo is not null) StatusText = $"已定位视频：{SelectedVideo.FileName}";
    }

    public void UpdateSelection(IEnumerable<VideoItemViewModel> videos) => _selectedVideos = videos.Distinct().ToArray();
    public void UpdateVideoFaceSelection(IEnumerable<VideoFaceItemViewModel> faces) => _selectedVideoFaces = faces.Distinct().ToArray();

    partial void OnSelectedVideoChanged(VideoItemViewModel? value)
    {
        if (!_watchingVideoNaming && value is not null && _services.SyncClient is { UsesAccountSpace: true } sync)
        {
            WeakEventManager<IndexSyncClient, VideoNamingSettlement>.AddHandler(
                sync, nameof(IndexSyncClient.VideoNamingSettled), OnVideoNamingSettled);
            _watchingVideoNaming = true;
        }
        _selectedVideoLoadCancellation?.Cancel();
        _selectedVideoLoadCancellation?.Dispose();
        _selectedVideoLoadCancellation = null;
        // Selection belongs to a single video. WPF may keep an old selected
        // face while the new video's list is loading, so never let toolbar
        // commands operate on that stale face.
        _selectedVideoFaces = [];
        SelectedVideoFace = null;
        Frames.Clear();
        VideoFaces.Clear();
        FilteredVideoFaces.Clear();
        VideoFaceGroups.Clear();
        if (value is null)
        {
            TranscriptText = "尚未转写"; PeopleTimelineText = "尚未分析视频人物"; SummaryText = "尚未生成融合摘要";
            VideoFaces.Clear(); FilteredVideoFaces.Clear(); VideoFaceGroups.Clear();
            return;
        }
        TranscriptText = "正在加载转写…";
        PeopleTimelineText = "正在加载人物标注…";
        SummaryText = "正在加载摘要…";
        var cancellation = _selectedVideoLoadCancellation = new CancellationTokenSource();
        _selectedVideoLoad = LoadSelectedVideoAsync(value, cancellation.Token);
    }

    private async Task LoadSelectedVideoAsync(VideoItemViewModel selected, CancellationToken cancellationToken)
    {
        using var foreground = remoteMode ? AppServices.ForegroundReads.Enter() : null;
        var started = Stopwatch.StartNew();
        var metadataLoaded = false;
        try
        {
        if (remoteMode && remoteFrameLoader is null && _services.Gateway is Picer.Core.Gateway.HttpIndexGateway directGateway)
        {
            await LoadRemoteVideoDetailsAsync(directGateway, selected, cancellationToken, started);
            return;
        }
        var snapshot = await UiWork.ReadSnapshotAsync("VideoDetails.Snapshot", repository.Database, connection =>
        {
            var reader = new VideoRepository(connection);
            var video = reader.Get(selected.Record.Id) ?? throw new InvalidOperationException("video_reference_missing");
            return (
                Video: video,
                Transcript: reader.GetTranscript(video.Id),
                Timeline: faceTimeline?.WithDatabase(connection).GetTimeline(video.Id),
                Summary: reader.GetSummary(video.Id),
                Frames: reader.GetKeyframes(video.Id, existingOnly: !remoteMode).ToArray(),
                People: peopleService is null ? [] : new PeopleService(connection).GetNames().ToArray(),
                Checkpoint: connection.GetMirrorCheckpoint());
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectedVideo?.Record.Id != selected.Record.Id) return;
        AppLogger.Info($"视频详情加载：video={selected.Record.Id}; frames={snapshot.Frames.Length}; videoFaces={snapshot.Timeline?.Count ?? 0}; remote={remoteMode}");
        TranscriptText = ExtractTranscriptText(snapshot.Transcript);
        SummaryText = snapshot.Summary ?? "尚未生成融合摘要";
        PeopleTimelineText = FormatTimeline(snapshot.Timeline);
        PopulateVideoFaces(snapshot.Timeline ?? [], snapshot.People);
        metadataLoaded = true;
        if (remoteMode && remoteFrameLoader is null && _services.Gateway is Picer.Core.Gateway.HttpIndexGateway detailsGateway)
        {
            var cacheRoot = _services.RemoteVideoCacheRoot ?? AppServices.RemoteDataRoot;
            var model = faceTimeline?.PreferredModelVersion ?? "legacy-video";
            var epoch = snapshot.Checkpoint?.Epoch ?? "";
            foreach (var frame in GetCachedRemoteFrames(snapshot.Frames, snapshot.Video.Id, cacheRoot, _services.RemoteThumbnails, snapshot.Video))
                Frames.Add(CreateVideoKeyframeItem(frame, snapshot.Video));
            var details = await Services.VideoDetailsCache.ReadAsync(cacheRoot, snapshot.Video, model, epoch, cancellationToken);
            if (details is null || details.Revision != snapshot.Checkpoint?.MetadataRevision)
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    var fresh = await detailsGateway.GetVideoDetailsAsync(snapshot.Video.Id, model, deadline.Token);
                    if (fresh is not null && Services.VideoDetailsCache.Matches(fresh, snapshot.Video, snapshot.Checkpoint?.Epoch ?? fresh.Epoch))
                    {
                        details = fresh;
                        await Services.VideoDetailsCache.SaveAsync(cacheRoot, model, fresh, cancellationToken);
                    }
                    else StatusText = "详情尚未同步或索引已变化；当前保留本地缓存，请刷新索引后重试";
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
                { StatusText = "远程详情暂不可达，当前显示本地缓存"; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (details is not null)
            {
                snapshot.Transcript = details.Transcript; snapshot.Summary = details.Summary;
                snapshot.Frames = details.Frames.ToArray(); snapshot.Timeline = details.Timeline;
                TranscriptText = ExtractTranscriptText(snapshot.Transcript);
                SummaryText = snapshot.Summary ?? "服务端尚未生成融合摘要";
                PeopleTimelineText = FormatTimeline(snapshot.Timeline);
                PopulateVideoFaces(snapshot.Timeline, snapshot.People);
            }
            Frames.Clear();
        }
        AppLogger.Info($"Video people annotation projection: video={selected.Record.Id}; preferredModel={faceTimeline?.PreferredModelVersion ?? "none"}; resolvedModels={string.Join(',', snapshot.Timeline?.Select(face => face.ModelVersion).Distinct(StringComparer.OrdinalIgnoreCase) ?? [])}; indexedFaces={selected.FaceReview.Total}; displayedFaces={snapshot.Timeline?.Count ?? 0}; analysisStatus={selected.FaceReview.AnalysisStatus ?? "none"}");
        if (remoteMode && remoteFrameLoader is null && _services.Gateway is Picer.Core.Gateway.HttpIndexGateway)
        {
            var cached = GetCachedRemoteFrames(snapshot.Frames, snapshot.Video.Id, _services.RemoteVideoCacheRoot ?? AppServices.RemoteDataRoot, _services.RemoteThumbnails, snapshot.Video);
            foreach (var frame in cached) Frames.Add(CreateVideoKeyframeItem(frame, snapshot.Video));
            var cachedPaths = cached.GroupBy(frame => frame.TimestampSeconds)
                .ToDictionary(group => group.Key, group => group.First().Path);
            PopulateVideoFaces(snapshot.Timeline?.Select(face => cachedPaths.TryGetValue(face.TimestampSeconds, out var path)
                ? face with { KeyframePath = path } : face).ToArray() ?? [], snapshot.People);
        }
        var frameProgressActive = true;
        var frames = remoteMode
            ? await (remoteFrameLoader is not null
                ? remoteFrameLoader(snapshot.Frames, snapshot.Video.Id, cancellationToken)
                : MaterializeRemoteFramesAsync(_services, snapshot.Frames, snapshot.Video, cancellationToken,
                    progress: new Progress<VideoKeyframe>(frame =>
                    {
                        if (frameProgressActive && !cancellationToken.IsCancellationRequested && SelectedVideo?.Record.Id == selected.Record.Id
                            && !Frames.Any(item => item.Path == frame.Path)) Frames.Add(CreateVideoKeyframeItem(frame, snapshot.Video));
                    })))
            : snapshot.Frames;
        frameProgressActive = false;
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectedVideo?.Record.Id != selected.Record.Id) return;
        AppLogger.Info($"Video keyframes materialized: video={selected.Record.Id}; requested={snapshot.Frames.Length}; available={frames.Count}; elapsedMs={started.ElapsedMilliseconds}");
        if (frames.Count < snapshot.Frames.Length)
            StatusText = $"关键帧已加载 {frames.Count}/{snapshot.Frames.Length}，部分暂不可用，请重试";
        // Service mode cannot open the source-machine path in the mirrored
        // timeline. Rebind video-face cards to the downloaded keyframe cache.
        var timeline = snapshot.Timeline;
        if (remoteMode && timeline is not null)
        {
            var cachedByTimestamp = frames.GroupBy(frame => frame.TimestampSeconds)
                .ToDictionary(group => group.Key, group => group.First().Path);
            timeline = timeline.Select(face => cachedByTimestamp.TryGetValue(face.TimestampSeconds, out var path)
                ? face with { KeyframePath = path }
                : face).ToArray();
        }
        PeopleTimelineText = FormatTimeline(timeline);
        PopulateVideoFaces(timeline ?? [], snapshot.People);
        AppLogger.Info($"视频人物标注已绑定：video={selected.Record.Id}; displayedFaces={timeline?.Count ?? 0}; cachedFrames={frames.Count}");
        Frames.Clear();
        await UiWork.AddInBatchesAsync(frames, frame => Frames.Add(CreateVideoKeyframeItem(frame, snapshot.Video)), cancellationToken, batchSize: 30);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (cancellationToken.IsCancellationRequested || SelectedVideo?.Record.Id != selected.Record.Id) return;
            if (!metadataLoaded)
            {
                TranscriptText = "转写信息加载失败，请重试";
                PeopleTimelineText = "人物标注加载失败，请重试";
                SummaryText = "摘要加载失败，请重试";
            }
            StatusText = metadataLoaded ? "关键帧加载失败，已保留转写、摘要和人物标注，请重试" : "视频详情加载失败，请重试";
            AppLogger.Error($"Video details load failed: video={selected.Record.Id}; remote={remoteMode}; elapsedMs={started.ElapsedMilliseconds}", exception);
        }
    }

    private async Task LoadRemoteCatalogAsync(string? query, CancellationToken cancellationToken, Stopwatch started)
    {
        var rows = new List<VideoRecord>();
        var faceReviews = new Dictionary<long, VideoFaceReviewSummary>();
        var keyframeCounts = new Dictionary<long, int>();
        string? cursor = null;
        do
        {
            var page = await _services.Gateway.SearchVideosAsync(new GatewayVideoQuery(Query: query, IncludeMissing: false),
                pageSize: 500, cursor: cursor, cancellationToken: cancellationToken);
            rows.AddRange(page.Items);
            if (page.FaceReviewSummaries is not null)
                foreach (var entry in page.FaceReviewSummaries) faceReviews[entry.Key] = entry.Value;
            if (page.KeyframeCounts is not null)
                foreach (var entry in page.KeyframeCounts) keyframeCounts[entry.Key] = entry.Value;
            cursor = page.NextCursor;
        } while (cursor is not null);
        cancellationToken.ThrowIfCancellationRequested();
        ApplyCatalog(rows.Select(video => new VideoItemViewModel(video,
            keyframeCounts.GetValueOrDefault(video.Id), faceReviews.GetValueOrDefault(video.Id) ??
                new VideoFaceReviewSummary(0, 0, 0, 0, video.PersonAnalysisStatus))).ToArray(),
            string.IsNullOrWhiteSpace(query) ? $"共 {rows.Count} 个视频（来自索引服务）" : $"索引服务搜索命中 {rows.Count} 个视频");
        AppLogger.Info($"Video catalog loaded from IndexService: count={Videos.Count}; elapsedMs={started.ElapsedMilliseconds}");
    }

    private async Task LoadRemoteVideoDetailsAsync(Picer.Core.Gateway.HttpIndexGateway gateway,
        VideoItemViewModel selected, CancellationToken cancellationToken, Stopwatch started)
    {
        TranscriptText = "正在从索引服务读取转写…";
        PeopleTimelineText = "正在从索引服务读取人物标注…";
        SummaryText = "正在从索引服务读取摘要…";
        var model = faceTimeline?.PreferredModelVersion ?? "legacy-video";
        var details = await gateway.GetVideoDetailsAsync(selected.Record.Id, model, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectedVideo?.Record.Id != selected.Record.Id) return;
        if (details is null)
        {
            TranscriptText = "索引服务没有返回此视频的详情";
            PeopleTimelineText = "暂无视频人物标注";
            SummaryText = "暂无摘要";
            return;
        }
        TranscriptText = ExtractTranscriptText(details.Transcript);
        SummaryText = details.Summary ?? "服务端尚未生成融合摘要";
        foreach (var cached in GetCachedRemoteFrames(details.Frames, details.Video.Id, _services.RemoteVideoCacheRoot ?? AppServices.RemoteDataRoot, _services.RemoteThumbnails, details.Video))
            Frames.Add(CreateVideoKeyframeItem(cached, details.Video));
        var people = await _services.Gateway.ListPeopleAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var frames = await MaterializeRemoteFramesAsync(_services, details.Frames, details.Video, cancellationToken,
            progress: new Progress<VideoKeyframe>(frame =>
            {
                if (!cancellationToken.IsCancellationRequested && SelectedVideo?.Record.Id == selected.Record.Id &&
                    !Frames.Any(item => Math.Abs(item.TimestampSeconds - frame.TimestampSeconds) < .001))
                    Frames.Add(CreateVideoKeyframeItem(frame, details.Video));
            }));
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectedVideo?.Record.Id != selected.Record.Id) return;
        var timeline = faceTimeline is null ? details.Timeline :
            await UiWork.ReadSnapshotAsync("VideoPeople.PendingReview", repository.Database,
                reader => faceTimeline.WithDatabase(reader).ApplyPendingReviews(selected.Record.Id, details.Timeline), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectedVideo?.Record.Id != selected.Record.Id) return;
        PeopleTimelineText = FormatTimeline(timeline);
        PopulateVideoFaces(timeline, people, frames);
        await RestoreQueuedVideoNamingAsync(selected.Record.Id, cancellationToken);
        Frames.Clear();
        await UiWork.AddInBatchesAsync(frames, frame => Frames.Add(CreateVideoKeyframeItem(frame, details.Video)), cancellationToken, batchSize: 30);
        AppLogger.Info($"Video details loaded from IndexService: video={selected.Record.Id}; frames={frames.Count}; faces={details.Timeline.Count}; elapsedMs={started.ElapsedMilliseconds}");
        StatusText = $"服务端视频详情已加载：关键帧 {frames.Count}/{details.Frames.Count}，人物 {details.Timeline.Count}"
            + (frames.Count < details.Frames.Count ? "，部分暂不可用，请重试" : "");
    }

    partial void OnSelectedVideoFaceGroupChanged(VideoFaceGroupViewModel? value) => ApplyVideoFaceFilter();

    private VideoKeyframeItemViewModel CreateVideoKeyframeItem(VideoKeyframe frame, VideoRecord video)
    {
        var cache = _services.RemoteThumbnails;
        if (!remoteMode || cache?.IsCachePath(frame.Path) != true) return new(frame);
        return new(frame, () => cache.OpenReadPath(frame.Path));
    }

    private void PopulateVideoFaces(IReadOnlyList<VideoFaceTimelineRecord> faces, IReadOnlyList<PersonSummary>? people = null,
        IReadOnlyList<VideoKeyframe>? remoteFrames = null)
    {
        VideoFaces.Clear();
        foreach (var face in faces)
        {
            var framePath = remoteFrames is { Count: > 0 }
                ? remoteFrames.MinBy(frame => Math.Abs(frame.TimestampSeconds - face.TimestampSeconds))?.Path
                : null;
            var item = new VideoFaceItemViewModel(face, _services, framePath);
            VideoFaces.Add(item);
        }
        ScheduleVideoFaceThumbnails();
        VideoPeople.Clear();
        foreach (var person in people ?? []) VideoPeople.Add(person);
        RebuildVideoFaceGroups(faces);
    }

    private void RebuildVideoFaceGroups(IReadOnlyList<VideoFaceTimelineRecord> faces)
    {
        var selectedKey = SelectedVideoFaceGroup?.Key ?? "all";
        VideoFaceGroups.Clear();
        VideoFaceGroups.Add(new("all", $"全部人脸（{faces.Count}）"));
        VideoFaceGroups.Add(new("pending", $"待确认（{faces.Count(face => face.AssignmentState is null)}）"));
        foreach (var group in faces.Where(face => face.AssignmentState == "confirmed" && face.AssignedPersonId is not null)
                     .GroupBy(face => new { Id = face.AssignedPersonId!.Value, Name = face.AssignedPersonName }).OrderBy(group => group.Key.Name))
            VideoFaceGroups.Add(new($"person:{group.Key.Id}", $"{group.Key.Name}（{group.Count()}）", group.Key.Id));
        VideoFaceGroups.Add(new("ignored", $"不分类（{faces.Count(face => face.AssignmentState == "ignored")}）"));
        SelectedVideoFaceGroup = VideoFaceGroups.FirstOrDefault(group => group.Key == selectedKey) ?? VideoFaceGroups[0];
        ApplyVideoFaceFilter();
    }

    private void ApplyVideoFaceFilter()
    {
        var group = SelectedVideoFaceGroup;
        var values = group?.Key switch
        {
            "pending" => VideoFaces.Where(face => face.Record.AssignmentState is null),
            "ignored" => VideoFaces.Where(face => face.Record.AssignmentState == "ignored"),
            _ when group?.PersonId is long personId => VideoFaces.Where(face => face.Record.AssignedPersonId == personId),
            _ => VideoFaces
        };
        FilteredVideoFaces.Clear();
        foreach (var face in values) FilteredVideoFaces.Add(face);
    }

    private void ScheduleVideoFaceThumbnails()
    {
        Volatile.Write(ref _videoFaceThumbnailRequestTicks, DateTime.UtcNow.Ticks);
        if (_videoFaceThumbnailWorker is null || _videoFaceThumbnailWorker.IsCompleted)
            _videoFaceThumbnailWorker = LoadVideoFaceThumbnailsWhenIdleAsync();
    }

    private async Task LoadVideoFaceThumbnailsWhenIdleAsync()
    {
        await Task.Delay(500);
        while (true)
        {
            var remaining = Volatile.Read(ref _videoFaceThumbnailRequestTicks) + TimeSpan.TicksPerMillisecond * 500 - DateTime.UtcNow.Ticks;
            if (remaining > 0) { await Task.Delay(TimeSpan.FromTicks(remaining)); continue; }
            var pending = VideoFaces.Where(face => !face.HasThumbnail && !face.IsThumbnailLoading && !face.ThumbnailLoadAttempted).Take(8).ToArray();
            if (pending.Length == 0) return;
            await Task.WhenAll(pending.Select(face => face.LoadThumbnailAsync()));
        }
    }

    [RelayCommand]
    private async Task ConfirmVideoFaceAsync()
    {
        var faces = GetSelectedVideoFaces();
        if (faces.Length == 0 || faceTimeline is null) { StatusText = "请先选择视频人脸"; return; }
        // When a named person is selected, “Yes” confirms that identity and can
        // correct an existing assignment. Otherwise it accepts model suggestions.
        var target = SelectedVideoPerson;
        var confirmable = target is null
            ? faces.Where(face => face.Record.SuggestedPersonId is not null).ToArray()
            : faces;
        if (confirmable.Length == 0) { StatusText = "所选人脸没有待确认推荐；请选择人物后点击“是”进行确认或更正"; return; }
        await SaveVideoFaceReviewAsync(confirmable.Select(face => new VideoFaceReviewChange(face.Record.FaceId,
            VideoFaceReviewAction.Confirm, target?.Id ?? face.Record.SuggestedPersonId!.Value, face.Record.SuggestedPersonId)).ToArray(),
            target is null
            ? $"已确认 {confirmable.Length} 张视频人脸"
            : $"已将 {confirmable.Length} 张视频人脸确认归入“{target.DisplayName}”");
    }

    [RelayCommand]
    private async Task AssignVideoFaceAsync()
    {
        var faces = GetSelectedVideoFaces();
        if (faces.Length == 0 || SelectedVideoPerson is null || faceTimeline is null) { StatusText = "请选择视频人脸和正确人物"; return; }
        var person = SelectedVideoPerson;
        await SaveVideoFaceReviewAsync(faces.Select(face => new VideoFaceReviewChange(face.Record.FaceId,
            VideoFaceReviewAction.Confirm, person.Id, face.Record.SuggestedPersonId)).ToArray(),
            $"已将 {faces.Length} 张视频人脸归入“{person.DisplayName}”");
    }

    [RelayCommand]
    private async Task RejectVideoFaceSuggestionAsync()
    {
        var faces = GetSelectedVideoFaces().Where(face => face.Record.SuggestedPersonId is not null).ToArray();
        if (faces.Length == 0 || faceTimeline is null) { StatusText = "所选人脸没有推荐人物"; return; }
        await SaveVideoFaceReviewAsync(faces.Select(face => new VideoFaceReviewChange(face.Record.FaceId,
            VideoFaceReviewAction.Reject, face.Record.SuggestedPersonId)).ToArray(),
            $"已否定 {faces.Length} 张人脸的推荐，请选择正确人物");
    }

    [RelayCommand]
    private async Task IgnoreVideoFaceAsync()
    {
        var faces = GetSelectedVideoFaces();
        if (faces.Length == 0 || faceTimeline is null) { StatusText = "请先选择视频人脸"; return; }
        await SaveVideoFaceReviewAsync(faces.Select(face => new VideoFaceReviewChange(face.Record.FaceId,
            VideoFaceReviewAction.Ignore)).ToArray(), $"已将 {faces.Length} 张视频人脸标记为不分类");
    }

    [RelayCommand]
    private async Task ClearVideoFaceAssignmentAsync()
    {
        var faces=GetSelectedVideoFaces();
        if(faces.Length==0 || faceTimeline is null) { StatusText="请先选择视频人脸";return; }
        await SaveVideoFaceReviewAsync(faces.Select(face => new VideoFaceReviewChange(face.Record.FaceId,
            VideoFaceReviewAction.Unassign)).ToArray(), $"已将 {faces.Length} 张视频人脸移回待分类");
    }

    private VideoFaceItemViewModel[] GetSelectedVideoFaces()
    {
        if (SelectedVideo is null) return [];
        var visibleFaces = VideoFaces.Select(face => face.Record.FaceId).ToHashSet();
        var selected = _selectedVideoFaces
            .Where(face => visibleFaces.Contains(face.Record.FaceId) && !face.IsNamingPending)
            .ToArray();
        if (selected.Length > 0) return selected;
        return SelectedVideoFace is { IsNamingPending: false } face && visibleFaces.Contains(face.Record.FaceId)
            ? [face]
            : [];
    }

    private async Task SaveVideoFaceReviewAsync(VideoFaceReviewChange[] changes, string message)
    {
        if (_writingVideoFaceReview || faceTimeline is null || SelectedVideo is not { } selected) return;
        _writingVideoFaceReview = true;
        try
        {
            var receipt = await UiWork.RunDatabaseAsync("VideoPeople.SaveReview",
                () => faceTimeline.ApplyReversibleReviewBatch(changes));
            if (!_videoReviewHistory.TryGetValue(selected.Record.Id, out var history))
                _videoReviewHistory.Add(selected.Record.Id, history = []);
            history.Add(receipt);
            await UpdateAndPublishVideoFaceReviewAsync(selected.Record.Id, changes.Select(change => change.FaceId).Distinct().ToArray(), message);
        }
        catch (Exception exception)
        {
            StatusText = "视频人物标注未能写入本机，请重试";
            AppLogger.Warn($"Video face review write failed; errorType={exception.GetType().Name}");
        }
        finally { _writingVideoFaceReview = false; }
    }

    public async Task UndoVideoFaceReviewAsync()
    {
        if (_writingVideoFaceReview) return;
        if (faceTimeline is null || SelectedVideo?.Record.Id is not long videoId)
        {
            StatusText = "当前视频没有可撤销的人脸标注";
            return;
        }
        if (!_videoReviewHistory.TryGetValue(videoId, out var history) || history.Count == 0)
        {
            await CancelQueuedVideoNamingAsync(videoId);
            return;
        }
        var receipt = history[^1];
        _writingVideoFaceReview = true;
        try
        {
            var restored = await UiWork.RunDatabaseAsync("VideoPeople.UndoReview", () => faceTimeline.UndoReviewBatch(receipt));
            history.RemoveAt(history.Count - 1);
            AdvanceVideoUndoHistory(history, receipt.Before, restored);
            await UpdateAndPublishVideoFaceReviewAsync(videoId, receipt.Before.Select(face => face.FaceId).ToArray(),
                "已撤销上一次视频人脸标注");
        }
        catch (InvalidOperationException exception) when (exception.Message == "video_face_review_undo_conflict")
        {
            history.RemoveAt(history.Count - 1);
            StatusText = "视频人脸归属已变化，撤销需要复核";
        }
        catch (Exception exception)
        {
            StatusText = "视频人脸标注未能撤销，请重试";
            AppLogger.Warn($"Video face review undo failed; errorType={exception.GetType().Name}");
        }
        finally { _writingVideoFaceReview = false; }
    }

    private async Task CancelQueuedVideoNamingAsync(long videoId)
    {
        if (_services.SyncClient is not { UsesAccountSpace: true } sync)
        {
            StatusText = "当前视频没有可撤销的人脸标注";
            return;
        }
        _writingVideoFaceReview = true;
        try
        {
            _videoNamingUndo.TryGetValue(videoId, out var operationId);
            var outcome = await Task.Run(() =>
            {
                using var connection = repository.Database.OpenIndependentConnection();
                var epoch = connection.GetMirrorCheckpoint()?.Epoch;
                var operation = epoch is null ? null : connection.GetLatestVideoNaming(epoch, videoId);
                var candidate = operationId ?? operation?.OperationId;
                var canceled = epoch is not null && candidate is not null && connection.CancelUnsentVideoNaming(epoch, candidate);
                return (Canceled: canceled, Operation: operation);
            });
            if (!outcome.Canceled && outcome.Operation is { UndoToken: { } token } sent)
            {
                StatusText = "正在提交视频归类撤销…";
                await sync.UndoVideoNamingAsync(repository.Database, token, sent.FaceIds);
                _videoNamingUndo.Remove(videoId);
                return;
            }
            if (outcome.Canceled) _videoNamingUndo.Remove(videoId);
            if (SelectedVideo?.Record.Id != videoId) return;
            await RestoreQueuedVideoNamingAsync(videoId);
            if (SelectedVideo?.Record.Id == videoId)
                StatusText = outcome.Canceled ? "已取消尚未发送的视频人物新建"
                    : outcome.Operation is not null ? "这条视频人物新建暂不可撤销" : "当前视频没有可撤销的人脸标注";
        }
        catch (Exception exception)
        {
            StatusText = "视频人物归类撤销未获确认，请查看同步结果";
            AppLogger.Warn($"Video naming cancellation failed; errorType={exception.GetType().Name}");
            AppServices.QueueRemoteMirrorReconciliation("video naming undo deferred");
        }
        finally { _writingVideoFaceReview = false; }
    }

    private static void AdvanceVideoUndoHistory(IReadOnlyList<VideoFaceReviewUndo> history,
        VideoFaceReviewState[] before, VideoFaceReviewState[] restored)
    {
        // Rebase only an exact transition from the undo just committed.
        var restoredByFace = restored.ToDictionary(face => face.FaceId);
        var transitions = before.Where(face => (restoredByFace[face.FaceId] with { UpdatedUtc = face.UpdatedUtc }) == face)
            .ToDictionary(face => face.FaceId);
        for (var index = history.Count - 1; index >= 0 && transitions.Count > 0; index--)
        {
            var previous = history[index].After;
            for (var faceIndex = 0; faceIndex < previous.Length; faceIndex++)
            {
                var expected = previous[faceIndex];
                if (transitions.Remove(expected.FaceId, out var original) && original == expected)
                    previous[faceIndex] = restoredByFace[expected.FaceId];
            }
        }
    }

    private async Task UpdateAndPublishVideoFaceReviewAsync(long videoId, long[] faceIds, string message)
    {
        var revision = ++_videoFaceReviewRevision;
        if (SelectedVideo?.Record.Id == videoId)
            StatusText = _services.ServiceMode ? message + "，后台正在同步" : message;
        await RefreshVideoFaceReviewAsync(videoId, faceIds);
        _ = PublishVideoFaceReviewAsync(videoId, faceIds, revision, message);
    }

    private async Task PublishVideoFaceReviewAsync(long videoId, long[] faceIds, long revision, string message)
    {
        try
        {
            if (_services.ServiceMode)
            {
                var sync = _services.SyncClient ?? throw new InvalidOperationException("video_face_sync_unavailable");
                await Task.Run(() => sync.PublishVideoFaceAssignmentsAsync(_services.Db, faceIds));
                if (SelectedVideo?.Record.Id == videoId && revision == _videoFaceReviewRevision)
                    StatusText = message;
            }
            else _services.QueueImmediateRemoteSync("视频人物标注写入");
            if (_identityChanged is not null) await _identityChanged();
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"Video face review synchronization deferred; errorType={exception.GetType().Name}");
            AppServices.QueueRemoteMirrorReconciliation("video face review deferred");
            await RefreshVideoFaceReviewAsync(videoId, faceIds);
            if (SelectedVideo?.Record.Id == videoId && revision == _videoFaceReviewRevision)
                StatusText = "视频人物标注已写入本机，请在同步后复核归属";
        }
    }

    private async Task RefreshVideoFaceReviewAsync(long videoId, long[] faceIds, bool refreshPeople = false)
    {
        if (faceTimeline is null || SelectedVideo?.Record.Id != videoId) return;
        try
        {
            var updated = await UiWork.ReadSnapshotAsync("VideoPeople.ReviewProjection", repository.Database,
                reader => (Faces: faceTimeline.WithDatabase(reader).GetTimeline(videoId)
                    .Where(face => faceIds.Contains(face.FaceId)).ToDictionary(face => face.FaceId),
                    People: refreshPeople ? new PeopleService(reader).GetNames() : null));
            if (SelectedVideo?.Record.Id != videoId) return;
            var selectedFace = SelectedVideoFace;
            foreach (var item in VideoFaces)
                if (updated.Faces.TryGetValue(item.Record.FaceId, out var face)) item.UpdateReview(face);
            if (updated.People is { } people)
            {
                var selectedPersonId = SelectedVideoPerson?.Id;
                VideoPeople.Clear();
                foreach (var person in people) VideoPeople.Add(person);
                SelectedVideoPerson = people.FirstOrDefault(person => person.Id == selectedPersonId);
            }
            var timeline = VideoFaces.Select(item => item.Record).ToArray();
            RebuildVideoFaceGroups(timeline);
            if (selectedFace is not null && FilteredVideoFaces.Contains(selectedFace)) SelectedVideoFace = selectedFace;
            PeopleTimelineText = FormatTimeline(timeline);
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"Video face review projection deferred; errorType={exception.GetType().Name}");
        }
    }

    private async Task RestoreQueuedVideoNamingAsync(long videoId, CancellationToken cancellationToken = default)
    {
        if (_services.SyncClient is not { UsesAccountSpace: true }) return;
        var pending = await UiWork.ReadSnapshotAsync("VideoPeople.PendingNaming", repository.Database,
            reader => reader.GetQueuedVideoPersonFaceIds(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectedVideo?.Record.Id != videoId) return;
        foreach (var card in VideoFaces) card.IsNamingPending = pending.Contains(card.Record.FaceId);
    }

    public async Task AssignVideoFaceToPersonAsync(VideoFaceItemViewModel face, PersonSummary person)
    {
        SelectedVideoFace = face;
        SelectedVideoPerson = person;
        await AssignVideoFaceAsync();
    }

    public async Task AssignSelectedVideoFacesToPersonAsync(PersonSummary person)
    {
        SelectedVideoPerson = person;
        await AssignVideoFaceAsync();
    }

    public Task CreatePersonAndAssignVideoFaceAsync(VideoFaceItemViewModel face, string name)
        => CreatePersonAndAssignVideoFacesAsync([face], name);

    public Task CreatePersonAndAssignSelectedVideoFacesAsync(string name)
        => CreatePersonAndAssignVideoFacesAsync(GetSelectedVideoFaces(), name);

    private async Task CreatePersonAndAssignVideoFacesAsync(VideoFaceItemViewModel[] faces, string name)
    {
        if (_writingVideoFaceReview || faces.Length == 0 || peopleService is null || faceTimeline is null || SelectedVideo is not { } selected ||
            faces.Any(face => face.IsNamingPending || !VideoFaces.Contains(face)))
        { StatusText = "请选择可编辑的视频人脸"; return; }
        name = name.Trim();
        if (name.Length is < 1 or > 100) { StatusText = "人物名称须为 1 至 100 个字符"; return; }
        var ids = faces.Select(face => face.Record.FaceId).Distinct().ToArray();
        _writingVideoFaceReview = true;
        try
        {
            if (_services.SyncClient is { UsesAccountSpace: true } sync)
            {
                var operationId = await sync.QueueFaceClassificationAsync(repository.Database,
                    new(ids, "create_video_person", NewPersonName: name));
                _videoNamingUndo[selected.Record.Id] = operationId;
                _videoReviewHistory.Remove(selected.Record.Id);
                if (SelectedVideo?.Record.Id == selected.Record.Id)
                {
                    foreach (var face in VideoFaces.Where(face => ids.Contains(face.Record.FaceId))) face.IsNamingPending = true;
                    StatusText = $"已记录 {ids.Length} 张视频人脸的新建归类，后台正在同步";
                }
                _ = PublishVideoNamingAsync(sync);
                return;
            }
            var person = await UiWork.RunDatabaseAsync("VideoPeople.CreateAndAssign",
                () => peopleService.CreateAndAssignVideoFaces(name, ids));
            _videoReviewHistory.Remove(selected.Record.Id);
            StatusText = $"已创建“{person.DisplayName}”并归入 {ids.Length} 张视频人脸";
            _services.QueueImmediateRemoteSync("视频人物标注写入");
            await RefreshVideoFaceReviewAsync(selected.Record.Id, ids, refreshPeople: true);
            if (_identityChanged is not null) _ = _identityChanged();
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"Video face naming write failed; errorType={exception.GetType().Name}");
            StatusText = "新建视频人物未能保存，请检查名称后重试";
        }
        finally { _writingVideoFaceReview = false; }
    }

    private async Task PublishVideoNamingAsync(IndexSyncClient sync)
    {
        try
        {
            await Task.Run(() => sync.ResumeFaceClassificationAsync(repository.Database));
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"Video face naming synchronization deferred; errorType={exception.GetType().Name}");
            AppServices.QueueRemoteMirrorReconciliation("video face naming deferred");
        }
    }

    private void OnVideoNamingSettled(object? sender, VideoNamingSettlement settlement)
    {
        _ = _videoDispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (SelectedVideo is not { } selected) return;
                await _selectedVideoLoad;
                var videoId = selected.Record.Id;
                if (SelectedVideo?.Record.Id != videoId ||
                    !VideoFaces.Any(face => settlement.FaceIds.Contains(face.Record.FaceId))) return;
                await RefreshVideoFaceReviewAsync(videoId, settlement.FaceIds.ToArray(), refreshPeople: !settlement.NeedsReview);
                await RestoreQueuedVideoNamingAsync(videoId);
                if (SelectedVideo?.Record.Id != videoId) return;
                StatusText = settlement.IsUndo
                    ? settlement.NeedsReview ? "视频人脸归属已变化，撤销需要复核" : "已撤销视频人脸归类，保留人物条目"
                    : settlement.NeedsReview ? "视频人物新建需要复核，请检查名称或刷新索引" : "视频人物已创建并归类";
                if (!settlement.NeedsReview && _identityChanged is not null) await _identityChanged();
            }
            catch (Exception exception)
            {
                AppLogger.Warn($"Video face naming view refresh deferred; errorType={exception.GetType().Name}");
            }
        }));
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        var started = Stopwatch.StartNew();
        AppLogger.Info($"视频扫描命令进入；remote={remoteMode}; isBusy={IsBusy}; videoCount={Videos.Count}");
        if (IsBusy)
        {
            StatusText = "当前已有视频任务正在执行，扫描请求已排队提示；请等待当前任务完成";
            AppLogger.Warn("视频扫描未启动：VideoViewModel.IsBusy=true");
            return;
        }
        IsBusy = true;
        StatusText = remoteMode ? "正在从 IndexService 刷新远程视频索引…" : "正在异步扫描本地视频文件…";
        try
        {
            if (remoteMode)
            {
                AppLogger.Info("视频扫描进入远程镜像刷新；sourceCount=" + _services.Db.GetSources().Count);
                using var refreshTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await _services.SyncRemoteVideosAsync(refreshTimeout.Token);
                }
                catch (OperationCanceledException) when (refreshTimeout.IsCancellationRequested)
                {
                    AppLogger.Warn("视频扫描远程镜像刷新超时；保留已有本地视频镜像，不继续阻塞界面");
                    StatusText = "远程视频索引刷新超时，已保留已有结果；请检查 IndexService 后重试";
                    await LoadAsync();
                    return;
                }
                await LoadAsync();
                StatusText = $"远程视频索引刷新完成：当前 {Videos.Count} 个视频";
                AppLogger.Info($"视频扫描远程镜像刷新完成；videoCount={Videos.Count}; elapsedMs={started.ElapsedMilliseconds}");
                return;
            }
            AppLogger.Info("视频扫描进入本地异步枚举；sourceCount=" + _services.Db.GetSources().Count);
            var count = await index.ScanLocalSourcesAsync();
            await LoadAsync();
            AppLogger.Info($"视频扫描本地完成；found={count}; videoCount={Videos.Count}; elapsedMs={started.ElapsedMilliseconds}");
            StatusText = $"扫描完成，共发现 {count} 个视频";
        }
        catch (Exception ex) { StatusText = $"扫描失败：{ex.Message}"; }
        finally { IsBusy = false; AppLogger.Info($"视频扫描命令退出；isBusy={IsBusy}; elapsedMs={started.ElapsedMilliseconds}"); }
    }

    [RelayCommand(CanExecute = nameof(CanStartOperation))]
    private async Task GenerateKeyframesAsync()
    {
        var targets = (_selectedVideos.Length > 0 ? _selectedVideos : SelectedVideo is null ? [] : [SelectedVideo]).ToArray();
        if (targets.Length == 0) { StatusText = "请先选择视频"; return; }
        IVideoMediaProcessor? mediaProcessor = keyframes;
        IDisposable? ownedProcessor = null;
        if (mediaProcessor is null && remoteMode)
        {
            var backend = AppPaths.LoadIndexBackend();
            if (backend.BaseUrl is { Length: > 0 } baseUrl &&
                Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var endpoint))
            {
                mediaProcessor = new ServiceVideoMediaProcessor(endpoint, backend.Token ?? "",
                    Path.Combine(AppServices.RemoteDataRoot, "remote-video-keyframes"),
                    AppServices.CreatePinnedServiceClient(backend, TimeSpan.FromMinutes(30)));
                ownedProcessor = (IDisposable)mediaProcessor;
                AppLogger.Info($"远程关键帧命令动态绑定 IndexService：endpoint={endpoint}");
            }
        }
        if (mediaProcessor is null)
        {
            StatusText = remoteMode ? "远程模式不能在本机生成关键帧，请在本地端生成后同步" : "FFmpeg尚未安装或路径无效";
            return;
        }
        IsBusy = true;
        var concurrency = Math.Min(3, Math.Max(2, Environment.ProcessorCount / 2));
        var generated = 0;
        var reused = 0;
        var failed = 0;
        var generatedFrames = 0;
        var completed = 0;
        var active = 0;
        var selectedId = SelectedVideo?.Record.Id;
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        IProgress<string> progress = new Progress<string>(message => StatusText = message);
        try
        {
            async Task ProcessAsync(VideoItemViewModel target)
            {
                await gate.WaitAsync();
                var video = target.Record;
                var running = Interlocked.Increment(ref active);
                progress.Report($"并行关键帧：完成 {Volatile.Read(ref completed)}/{targets.Length}，正在处理 {running} 个（最多 {concurrency} 个）");
                try
                {
                    if (video.DurationSeconds is null || video.Width <= 0 || video.Height <= 0)
                    {
                        try
                        {
                            var probe = await mediaProcessor.ProbeAsync(video);
                            await UiWork.RunDatabaseAsync(() => repository.SaveProbe(video.Id, probe, video));
                            _services.QueueImmediateRemoteSync("视频媒体信息写入");
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn($"视频元数据探测失败，将继续处理关键帧：{video.Path}；{CompactError(ex.Message)}");
                        }
                    }
                    var cached = await UiWork.ReadSnapshotAsync("Video.KeyframeState", repository.Database, reader => new VideoRepository(reader).GetKeyframes(video.Id, existingOnly: !remoteMode));
                    if (cached.Count > 0)
                    {
                        Interlocked.Increment(ref reused);
                        return;
                    }
                    var frames = await mediaProcessor.ExtractAsync(video);
                    if (frames.Count == 0) throw new InvalidOperationException("FFmpeg 未能从该视频提取任何画面");
                    await UiWork.RunDatabaseAsync(() => repository.SaveKeyframes(video.Id, frames, video));
                    _services.QueueImmediateRemoteSync("视频关键帧写入");
                    Interlocked.Increment(ref generated);
                    Interlocked.Add(ref generatedFrames, frames.Count);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    AppLogger.Error($"关键帧生成失败：{video.Path}", ex);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                    var done = Interlocked.Increment(ref completed);
                    progress.Report($"并行关键帧：完成 {done}/{targets.Length}；生成 {Volatile.Read(ref generated)}，复用 {Volatile.Read(ref reused)}，失败 {Volatile.Read(ref failed)}");
                    gate.Release();
                }
            }

            StatusText = $"正在启动并行关键帧任务（最多同时 {concurrency} 个）…";
            await Task.WhenAll(targets.Select(ProcessAsync));
            await LoadAsync();
            SelectedVideo = selectedId is null ? null : Videos.FirstOrDefault(item => item.Record.Id == selectedId);
            StatusText = $"并行关键帧完成：选择 {targets.Length} 个，生成 {generated} 个（{generatedFrames} 帧），复用 {reused} 个，失败 {failed} 个；并发数 {concurrency}";
        }
        finally
        {
            ownedProcessor?.Dispose();
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenSelected()
    {
        var selected = SelectedVideo;
        if (selected is null) { StatusText = "请先选择视频"; return; }
        if (remoteMode)
        {
            if (_services.Gateway is not IMediaAssetGateway gateway) { StatusText = "媒体服务不可用"; return; }
            await Picer.App.Services.MediaPlayback.OpenAsync(gateway, selected.Record.Id, true, selected.Record.Path, selected.Record.Sha256);
            return;
        }
        if (!File.Exists(selected.Record.Path)) { StatusText = "原视频当前不可用，请重新扫描来源"; return; }
        await Picer.App.Services.MediaPlayback.OpenLocalAsync(selected.Record.Path);
    }

    [RelayCommand]
    private void RevealSelected()
    {
        if (SelectedVideo is null) { StatusText = "请先选择视频"; return; }
        if (remoteMode)
        {
            StatusText = "远程模式不能定位源目录；原始文件由源机器代理提供";
            AppLogger.Info($"远程模式已阻止资源管理器定位视频源文件：video={SelectedVideo.Record.Id}");
            return;
        }
        var path = SelectedVideo.Record.Path;
        if (!File.Exists(path)) { StatusText = "原视频已移动或删除，请重新扫描或重新定位"; return; }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            StatusText = $"已在资源管理器中定位 {Path.GetFileName(path)}";
        }
        catch (Exception exception) { StatusText = $"无法在资源管理器中定位视频：{exception.Message}"; }
    }

    [RelayCommand(CanExecute = nameof(CanStartOperation))]
    private async Task TranscribeAsync()
    {
        if (SelectedVideo is null) { StatusText="请先选择视频"; return; }
        var video = SelectedVideo.Record;
        var activeTranscription = _services.CreateVideoTranscriptionService() ?? transcription;
        if (activeTranscription is null) { StatusText="请先在 AI 模型设置中为视频语音转文字选择可用的本地语音模型"; return; }
        var cachedRecord=await UiWork.ReadSnapshotAsync("Video.TranscriptState", repository.Database, reader => new VideoRepository(reader).GetTranscriptWithModel(video.Id));
        var cached=cachedRecord?.Json;
        if(cachedRecord is not null && string.Equals(cachedRecord.Value.ModelVersion, activeTranscription.ModelVersion, StringComparison.OrdinalIgnoreCase) && IsUsableTranscript(cached)){ TranscriptText=ExtractTranscriptText(cached); StatusText=$"已复用 {activeTranscription.ModelVersion} 转写缓存"; if (!ReferenceEquals(activeTranscription, transcription) && activeTranscription is IDisposable cachedDisposable) cachedDisposable.Dispose(); return; }
        IsBusy=true;
        try { StatusText=cached is null?$"正在使用 {activeTranscription.ModelVersion} 提取音频并转写…":"旧转写质量异常，正在重新识别…"; var json=await activeTranscription.TranscribeAsync(video);
            if (!IsUsableTranscript(json))
            {
                TranscriptText = "模型未能可靠识别出语音；未保存本次结果。音频可能以音乐、噪声或过短语音为主。";
                StatusText = "本地转写完成，但结果为空或存在明显重复幻觉，已拒绝缓存";
                return;
            }
            await UiWork.RunDatabaseAsync(()=>repository.SaveTranscript(video.Id,activeTranscription.ModelVersion,json,video));
            _services.QueueImmediateRemoteSync("视频转写写入");
            TranscriptText=ExtractTranscriptText(json); StatusText=$"本地转写完成（{activeTranscription.ModelVersion}）"; }
        catch(Exception ex){AppLogger.Error($"本地音频转写失败：{SelectedVideo?.Record.Path}",ex);StatusText=$"转写失败：{CompactError(ex.Message)}";} finally{if (!ReferenceEquals(activeTranscription, transcription) && activeTranscription is IDisposable disposable) disposable.Dispose();IsBusy=false;}
    }

    [RelayCommand]
    private async Task AnalyzePeopleAsync()
    {
        var selected = SelectedVideo;
        if(selected is null){StatusText="请先选择视频";AppLogger.Warn("视频人物分析未启动：没有选择视频");return;}
        if (remoteMode)
        {
            IsBusy = true;
            try
            {
                var backend = AppPaths.LoadIndexBackend();
                if (string.IsNullOrWhiteSpace(backend.BaseUrl)) throw new InvalidOperationException("IndexService 端点未配置");

                StatusText = $"正在通过 Service 分析视频人物：{selected.FileName}…";
                if (_services.Gateway is not HttpIndexGateway gateway)
                    throw new InvalidOperationException("IndexService 网关尚未连接");
                await gateway.AnalyzeVideoPeopleAsync(selected.Record.Id);
                StatusText = $"视频人物分析已完成：{selected.FileName}；正在同步人物标注…";
                try
                {
                    await _services.SyncRemoteMirrorAsync(requireMetadataSync: true);
                }
                catch (OperationCanceledException syncException)
                {
                    AppLogger.Warn($"视频人物分析完成但远程镜像同步延迟；video={selected.Record.Id}: {syncException.Message}");
                    throw new InvalidOperationException("本地索引同步已取消；Service 分析已经完成，请稍后重试同步，不要重新分析。");
                }
                catch (Exception)
                {
                    throw new InvalidOperationException("Service 已完成分析，但本地索引同步失败，请重试同步，不要重复分析。");
                }
                _selectedVideoLoadCancellation?.Cancel();
                _selectedVideoLoadCancellation?.Dispose();
                _selectedVideoLoadCancellation = new CancellationTokenSource();
                await LoadSelectedVideoAsync(selected, _selectedVideoLoadCancellation.Token);

                StatusText = $"视频人物分析任务已完成：{selected.FileName}";
                AppLogger.Info($"远程视频人物分析完成；video={selected.Record.Id}");
            }
            catch (Exception ex)
            {
                try
                {
                    await LoadAsync();
                    SelectedVideo = Videos.FirstOrDefault(video => video.Record.Id == selected.Record.Id);
                }
                catch (Exception refreshException) when (refreshException is OperationCanceledException or InvalidOperationException or HttpRequestException) { }
                StatusText = $"视频人物分析失败：{CompactError(ex.Message)}";
                AppLogger.Error($"远程视频人物分析失败；video={selected.Record.Id}", ex);
            }
            finally { IsBusy = false; }
            return;
        }
        if(faceTimeline is null){StatusText="人脸模型尚未就绪";AppLogger.Warn($"视频人物分析未启动：人脸模型不可用；video={selected.Record.Id}");return;}
        if(IsBusy){StatusText=$"已有视频任务正在执行，请完成后再分析 {selected.FileName}";AppLogger.Info($"视频人物分析未启动：已有任务占用；video={selected.Record.Id}");return;}
        StatusText=$"已收到人物分析请求：{selected.FileName}；正在检查关键帧…";
        AppLogger.Info($"视频人物分析请求：video={selected.Record.Id}; path={selected.Record.Path}");
        await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        var keyframeCount=await UiWork.ReadSnapshotAsync("VideoPeople.CheckKeyframes", repository.Database, reader=>new VideoRepository(reader).GetKeyframes(selected.Record.Id, existingOnly: !remoteMode).Count);
        if(keyframeCount==0){StatusText=$"无法分析 {selected.FileName}：尚未生成关键帧";AppLogger.Warn($"视频人物分析未启动：无关键帧；video={selected.Record.Id}");return;}
        IsBusy=true;
        try
        {
            StatusText=$"正在准备人物分析：{selected.FileName}，共 {keyframeCount} 张关键帧…";
            AppLogger.Info($"视频人物分析开始：video={selected.Record.Id}; keyframes={keyframeCount}");
            var progress = new Progress<(int Completed, int Total)>(value =>
                StatusText = $"正在分析 {selected.FileName}：关键帧 {value.Completed}/{value.Total}");
            var count=await faceTimeline.AnalyzeAsync(selected.Record, progress: progress);
            await UiWork.RunDatabaseAsync("VideoPeople.SaveCompleted",()=>repository.SavePersonAnalysisStatus(selected.Record.Id,"completed",selected.Record));
            _services.QueueImmediateRemoteSync("视频人物分析状态写入");
            var view=await UiWork.ReadSnapshotAsync("VideoPeople.LoadResult", repository.Database, reader=>(Timeline:faceTimeline.WithDatabase(reader).GetTimeline(selected.Record.Id),People:peopleService is null ? [] : new PeopleService(reader).GetAll().ToArray()));
            if(SelectedVideo?.Record.Id==selected.Record.Id){PeopleTimelineText=FormatTimeline(view.Timeline);PopulateVideoFaces(view.Timeline,view.People);}
            await LoadAsync();
            SelectedVideo=Videos.FirstOrDefault(video=>video.Record.Id==selected.Record.Id);
            StatusText=count==0?$"人物分析完成：{selected.FileName} 未检测到人脸":$"人物分析完成：{selected.FileName}，检测到 {count} 个人脸片段";
            AppLogger.Info($"视频人物分析完成：video={selected.Record.Id}; faces={count}");
        }
        catch(Exception ex){AppLogger.Error($"视频人物分析失败：{selected.Record.Path}", ex);await UiWork.RunDatabaseAsync("VideoPeople.SaveFailed",()=>repository.SavePersonAnalysisStatus(selected.Record.Id,"failed",selected.Record));_services.QueueImmediateRemoteSync("视频人物分析失败状态写入");StatusText=$"人物分析失败：{selected.FileName}；{CompactError(ex.Message)}；详细信息已写入日志";}finally{IsBusy=false;}
    }

    private string FormatTimeline(IReadOnlyList<VideoFaceTimelineRecord>? faces)
    {
        if (faces is null || faces.Count == 0)
            return SelectedVideo?.EmptyTimelineText(faceTimeline?.PreferredModelVersion) ?? "请选择视频查看人物标注";

        var timeline = string.Join(Environment.NewLine, faces.Select(face =>
            $"{TimeSpan.FromSeconds(face.TimestampSeconds):hh\\:mm\\:ss}  {face.EffectivePersonName ?? "未知人物"}  {(face.MatchConfidence is null ? "" : $"匹配 {face.MatchConfidence:P0}")}"));
        var usedModels = faces.Select(face => face.ModelVersion).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (usedModels.Length == 1 && !string.Equals(usedModels[0], faceTimeline?.PreferredModelVersion, StringComparison.OrdinalIgnoreCase))
            return $"备用模型空间：{usedModels[0]}{Environment.NewLine}{timeline}";
        return timeline;
    }

    [RelayCommand(CanExecute = nameof(CanStartOperation))]
    private async Task GenerateSummaryAsync()
    {
        if (SelectedVideo is null) { StatusText = "请先选择视频"; return; }
        if (summaryService is null) { StatusText = "视频摘要组件尚未就绪"; return; }
        var selected = SelectedVideo.Record;
        var configured = _services.CreateCloudVisionService(AiFeatureIds.VideoSummary);
        if (configured is null) { StatusText = "请先在 AI 模型设置中为视频内容总结选择本地 VL 或云端多模态模型"; return; }
        using var analyzer = configured.Value.Analyzer;
        if (await UiWork.ReadSnapshotAsync("Video.SummaryFrames", repository.Database, reader => new VideoRepository(reader).GetKeyframes(selected.Id, existingOnly: !remoteMode).Count) == 0) { StatusText = "请先生成关键帧"; return; }
        var transcriptNotice = await UiWork.ReadSnapshotAsync("Video.SummaryTranscript", repository.Database, reader => new VideoRepository(reader).GetTranscript(selected.Id)) is null ? "不含语音转写" : "包含本地语音转写文本";
        var locationNotice = configured.Value.Policy.IncludePreciseGps ? "允许提供该视频的精确位置" : "不提供精确位置";
        var confirmation = configured.Value.IsLocal
            ? $"将把关键帧拼图（最多12帧）经已配置索引服务转发至所选本地模型，{transcriptNotice}，{locationNotice}。是否继续？"
            : $"将上传去除元数据的关键帧拼图（最多12帧），{transcriptNotice}，{locationNotice}，用于生成视频融合摘要。原视频不会上传。是否继续？";
        if (MessageBox.Show(confirmation, configured.Value.IsLocal ? "确认本地视频分析" : "确认云端视频分析",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        IsBusy = true;
        try
        {
            StatusText = "正在生成并分析关键帧拼图…";
            var summaryFrames = await UiWork.ReadSnapshotAsync("Video.SummaryFrames", repository.Database, reader => new VideoRepository(reader).GetKeyframes(selected.Id, existingOnly: !remoteMode));
            if (remoteMode) summaryFrames = await MaterializeRemoteFramesAsync(_services, summaryFrames, selected.Id);
            var result = await summaryService.AnalyzeAsync(selected, analyzer, summaryFrames, CancellationToken.None, configured.Value.Policy);
            if (SelectedVideo?.Record.Id == selected.Id && SelectedVideo.Record.Sha256 == selected.Sha256)
                SummaryText = result.Summary;
            if (remoteMode) await _services.SyncLocalChangesToRemoteAsync();
            StatusText = $"视频融合摘要完成；本次估算费用 ¥{result.Usage?.EstimatedCostYuan ?? 0:0.0000}";
        }
        catch (Exception ex)
        {
            AppLogger.Error($"视频融合摘要失败；video={selected.Id}; remote={remoteMode}; endpoint=IndexService", ex);
            StatusText = $"视频融合摘要失败：{ex.Message}；详细信息已写入日志";
        }
        finally { IsBusy = false; }
    }

    internal static IReadOnlyList<VideoKeyframe> GetCachedRemoteFrames(
        IReadOnlyList<VideoKeyframe> frames, long videoId, string cacheRoot,
        Picer.Core.Gateway.RemoteThumbnailCache? cache = null, VideoRecord? video = null)
    {
        var directory = Path.Combine(cacheRoot, "remote-video-keyframes", videoId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return frames.Select((frame, ordinal) => frame with { Path = video is not null
            ? cache?.TryGet(Services.RemoteKeyframeAssets.Key(video, frame)) ?? RemoteFrameCachePath(directory, frame, ordinal)
            : RemoteFrameCachePath(directory, frame, ordinal) })
            .Where(frame => File.Exists(frame.Path) && new FileInfo(frame.Path).Length > 0).ToArray();
    }

    private static string RemoteFrameCachePath(string directory, VideoKeyframe frame, int ordinal) =>
        Path.Combine(directory, $"v2-{frame.Id}-{ordinal}-{frame.DifferenceHash}.jpg");

    internal static async Task<IReadOnlyList<VideoKeyframe>> MaterializeRemoteFramesAsync(
        ClientServices _services,
        IReadOnlyList<VideoKeyframe> frames, long videoId, CancellationToken cancellationToken = default)
    {
        if (_services.Gateway is not Picer.Core.Gateway.HttpIndexGateway gateway) return frames;
        var video = await UiWork.ReadSnapshotAsync("VideoFrames.Reference", _services.Videos.Database,
            connection => new VideoRepository(connection).Get(videoId), cancellationToken)
            ?? throw new InvalidOperationException("video_reference_missing");
        return await MaterializeRemoteFramesAsync(_services, frames, video, cancellationToken);
    }

    internal static async Task<IReadOnlyList<VideoKeyframe>> MaterializeRemoteFramesAsync(
        ClientServices _services, IReadOnlyList<VideoKeyframe> frames, VideoRecord video,
        CancellationToken cancellationToken = default, int maximumUsableFrames = int.MaxValue, IProgress<VideoKeyframe>? progress = null)
    {
        if (_services.Gateway is not Picer.Core.Gateway.HttpIndexGateway gateway) return frames;
        var videoId = video.Id;
        using var operation = VideoOperationLifetime.Begin(video.Path, cancellationToken);
        cancellationToken = operation.Token;
        var directory = Path.Combine(_services.RemoteVideoCacheRoot ?? AppServices.RemoteDataRoot, "remote-video-keyframes", videoId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        using var concurrency = new SemaphoreSlim(4, 4);
        async Task<VideoKeyframe?> Download(VideoKeyframe frame, int ordinal)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_services.RemoteThumbnails is not null)
            {
                try
                {
                    var cached = await Services.RemoteKeyframeAssets.GetAsync(_services, video, frame, ordinal, cancellationToken);
                    return cached is null ? null : frame with { Path = cached };
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or UnauthorizedAccessException)
                { AppLogger.Warn($"Shared keyframe unavailable; video={video.Id}; frame={frame.Id}; type={exception.GetType().Name}"); return null; }
            }
            // v2 files have passed image decoding before publication. The id
            // and ordinal also disambiguate rounded/equal frame timestamps.
            var target = RemoteFrameCachePath(directory, frame, ordinal);
            if (File.Exists(target) && new FileInfo(target).Length > 0)
                return frame with { Path = target };

            await concurrency.WaitAsync(cancellationToken);
            try
            {
                if (File.Exists(target) && new FileInfo(target).Length > 0)
                    return frame with { Path = target };
                try
                {
                    await using var stream = (frame.Id > 0 ? await gateway.OpenVideoKeyframeAsync(frame.Id, cancellationToken) : null)
                        ?? await gateway.OpenVideoKeyframeByOrdinalAsync(videoId, ordinal, cancellationToken);
                    if (stream is null)
                    {
                        AppLogger.Warn($"Remote keyframe binary unavailable: video={videoId}; frame={frame.Id}; ordinal={ordinal}; timestamp={frame.TimestampSeconds:0.###}");
                        return null;
                    }
                    await VideoKeyframeCache.WriteAsync(stream, target, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or
                    UnauthorizedAccessException or InvalidDataException)
                {
                    AppLogger.Warn($"Remote keyframe download failed: video={videoId}; frame={frame.Id}; ordinal={ordinal}; errorType={exception.GetType().Name}");
                    return null;
                }
                return frame with { Path = target };
            }
            finally
            {
                concurrency.Release();
            }
        }
        return await VideoFrameSelection.MaterializeAsync(frames, maximumUsableFrames, async (frame, ordinal) =>
        {
            var loaded = await Download(frame, ordinal);
            if (loaded is not null) progress?.Report(loaded);
            return loaded;
        }, cancellationToken);
    }

    private static string ExtractTranscriptText(string? json)
    {
        if(string.IsNullOrWhiteSpace(json)) return "尚未转写";
        try { using var document=JsonDocument.Parse(json); var texts=new List<string>(); Collect(document.RootElement,texts); return texts.Count==0?"转写完成，但没有识别到语音":string.Join(" ",texts); }
        catch(JsonException){return json;}
        static void Collect(JsonElement element,List<string> texts){
            if(element.ValueKind==JsonValueKind.Object){foreach(var property in element.EnumerateObject()){if(property.NameEquals("text")&&property.Value.ValueKind==JsonValueKind.String){var value=property.Value.GetString();if(!string.IsNullOrWhiteSpace(value))texts.Add(value.Trim());}else Collect(property.Value,texts);}}
            else if(element.ValueKind==JsonValueKind.Array)foreach(var child in element.EnumerateArray())Collect(child,texts);
        }
    }

    private static bool IsUsableTranscript(string? json)
    {
        var text = ExtractTranscriptText(json);
        if (string.IsNullOrWhiteSpace(text) || text.StartsWith("尚未", StringComparison.Ordinal) ||
            text.StartsWith("转写完成，但没有", StringComparison.Ordinal)) return false;
        var significant = text.Where(character => !char.IsWhiteSpace(character) && !char.IsPunctuation(character)).ToArray();
        if (significant.Length < 2) return false;
        var dominant = significant.GroupBy(character => character).Max(group => group.Count());
        return significant.Length < 12 || dominant < significant.Length * 0.65;
    }

    private static string CompactError(string message)
    {
        var firstLine = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
            ?? "未知错误";
        return firstLine.Length <= 180 ? firstLine : firstLine[..180] + "…";
    }

    private bool CanStartOperation() => !IsBusy;
}

public sealed class VideoItemViewModel
{
    public VideoItemViewModel(VideoRecord record, int keyframeCount, VideoFaceReviewSummary? faceReview = null)
    {
        Record = record;
        KeyframeCount = keyframeCount;
        FaceReview = faceReview is null
            ? new(0, 0, 0, 0, record.PersonAnalysisStatus)
            : faceReview.AnalysisStatus is null && record.PersonAnalysisStatus is not null
                ? faceReview with { AnalysisStatus = record.PersonAnalysisStatus }
                : faceReview;
    }
    public VideoRecord Record { get; }
    public string FileName => System.IO.Path.GetFileName(Record.Path);
    public string Path => Record.Path;
    public string Duration => Record.DurationSeconds is null ? "未探测" : TimeSpan.FromSeconds(Record.DurationSeconds.Value).ToString(@"hh\:mm\:ss");
    public string Resolution => Record.Width > 0 ? $"{Record.Width}×{Record.Height}" : "未知";
    public int KeyframeCount { get; }
    public VideoFaceReviewSummary FaceReview { get; }
    public bool HasPendingFaces => FaceReview.Pending > 0;
    public bool HasFailedFaceAnalysis => FaceReview.AnalysisStatus == "failed";
    public bool HasCompletedWithoutFaces => FaceReview.AnalysisStatus == "completed" && FaceReview.Total == 0;
    public string EmptyTimelineText(string? preferredModel) => FaceReview.AnalysisStatus switch
    {
        "failed" => "人物分析失败，可重新分析",
        "completed" when FaceReview.Total == 0 => "已分析·未发现人脸",
        "completed" => $"索引中有 {FaceReview.Total} 条人脸记录，但默认模型空间“{preferredModel ?? "未知"}”无可显示结果；可能是关键帧关联缺失。",
        _ when FaceReview.Total > 0 => $"索引中有 {FaceReview.Total} 条人脸记录，但默认模型空间“{preferredModel ?? "未知"}”无可显示结果；可能是关键帧关联缺失。",
        _ => "尚未分析视频人物"
    };
    /// <summary>按实际已有结果组合显示分析状态；没有结果时明确显示未分析。</summary>
    public string AnalysisStatusText
    {
        get
        {
            var parts = new List<string>(4);
            if (KeyframeCount > 0) parts.Add("帧");
            if (FaceReview.AnalysisStatus == "failed") parts.Add("人物失败");
            else if (FaceReview.AnalysisStatus == "running") parts.Add("人物分析中");
            if (FaceReview.Total > 0 || FaceReview.AnalysisStatus == "completed") parts.Add("人物");
            if (FaceReview.HasTranscript) parts.Add("对话");
            if (FaceReview.HasSummary) parts.Add("摘要");
            if (parts.Count == 0) parts.Add("未分析");
            return string.Join("|", parts);
        }
    }
    public string FaceReviewText => FaceReview.AnalysisStatus == "failed" ? "分析失败" : FaceReview.Total == 0
        ? FaceReview.AnalysisStatus == "completed" ? "已分析·未发现人脸" : "未分析"
        : FaceReview.Pending > 0
        ? $"待确认 {FaceReview.Pending}"
        : $"已完成 {FaceReview.Confirmed + FaceReview.Ignored}/{FaceReview.Total}";
}

public sealed partial class VideoKeyframeItemViewModel(VideoKeyframe frame, Func<Stream>? openRead = null) : ObservableObject
{
    public string Path { get; } = frame.Path;
    public string Timestamp => TimeSpan.FromSeconds(frame.TimestampSeconds).ToString(@"hh\:mm\:ss");
    public double TimestampSeconds => frame.TimestampSeconds;
    public object? Source => openRead is null ? Path : Thumbnail;
    [ObservableProperty] private BitmapImage? _thumbnail;
    private int _loadStarted;

    partial void OnThumbnailChanged(BitmapImage? value) => OnPropertyChanged(nameof(Source));

    public async Task LoadThumbnailAsync(CancellationToken cancellationToken = default)
    {
        if (openRead is null || Thumbnail is not null || Interlocked.Exchange(ref _loadStarted, 1) != 0) return;
        try
        {
            Thumbnail = await Task.Run(() => Picer.App.Services.ThumbnailBitmapLoader.Load(openRead()), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { Interlocked.Exchange(ref _loadStarted, 0); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException)
        { AppLogger.Warn($"Remote video keyframe decode failed; frame={frame.Id}; error={exception.GetType().Name}"); }
    }
}

public sealed record VideoFaceGroupViewModel(string Key, string DisplayName, long? PersonId = null);

public sealed partial class VideoFaceItemViewModel(VideoFaceTimelineRecord record, ClientServices? services = null,
    string? remoteFramePath = null, VideoRecord? remoteVideo = null, VideoKeyframe? remoteKeyframe = null,
    int remoteKeyframeOrdinal = -1) : ObservableObject
{
    private static readonly SemaphoreSlim CropSlots = new(2, 2);
    public VideoFaceTimelineRecord Record { get; private set; } = record;

    internal void UpdateReview(VideoFaceTimelineRecord face)
    {
        Record = Record with
        {
            AssignedPersonId = face.AssignedPersonId, AssignedPersonName = face.AssignedPersonName,
            AssignmentState = face.AssignmentState, SuggestedPersonId = face.SuggestedPersonId,
            SuggestedPersonName = face.SuggestedPersonName, MatchConfidence = face.MatchConfidence
        };
        OnPropertyChanged(nameof(Record));
        OnPropertyChanged(nameof(Identity));
        OnPropertyChanged(nameof(HasSuggestion));
    }
    public string KeyframePath => Record.KeyframePath;
    public string Timestamp => TimeSpan.FromSeconds(Record.TimestampSeconds).ToString(@"hh\:mm\:ss");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Identity))]
    private bool _isNamingPending;
    public string Identity => IsNamingPending ? "新建人物待同步" : Record.AssignmentState switch
    {
        "confirmed" => $"已确认：{Record.AssignedPersonName}",
        "ignored" => "不分类",
        _ when Record.SuggestedPersonName is not null => $"推荐：{Record.SuggestedPersonName}（{Record.MatchConfidence:P0}）",
        _ => "待确认"
    };
    public string ModelVersionText => string.Equals(Record.ModelVersion, "legacy-video", StringComparison.OrdinalIgnoreCase)
        ? "模型未知（旧记录，重新分析后可确认）"
        : string.Equals(Record.ModelVersion, "insightface-arcface", StringComparison.OrdinalIgnoreCase)
            ? "识别模型：InsightFace"
            : $"识别模型：{Record.ModelVersion}";
    public bool HasSuggestion => Record.IsSuggested;
    [ObservableProperty] private ImageSource? _thumbnail;
    [ObservableProperty] private bool _isThumbnailLoading;
    public bool HasThumbnail => Thumbnail is not null;
    public bool ThumbnailLoadAttempted { get; private set; }

    public async Task LoadThumbnailAsync(CancellationToken cancellationToken = default)
    {
        if (HasThumbnail || IsThumbnailLoading) return;
        IsThumbnailLoading = true;
        ThumbnailLoadAttempted = true;
        try
        {
        var framePath = !string.IsNullOrWhiteSpace(remoteFramePath) ? remoteFramePath : Record.KeyframePath;
        if (string.IsNullOrWhiteSpace(remoteFramePath) && remoteVideo is not null && remoteKeyframe is not null
            && services is { ServiceMode: true, RemoteThumbnails: not null })
            framePath = await Services.RemoteKeyframeAssets.GetAsync(services, remoteVideo, remoteKeyframe,
                remoteKeyframeOrdinal, cancellationToken, prefetch: true) ?? framePath;
        else if (!File.Exists(framePath) && services is { ServiceMode: true, RemoteThumbnails: not null })
        {
            var selected = await UiWork.ReadSnapshotAsync("VideoFace.FrameReference", services.Db, db =>
            {
                using var command = db.Command("SELECT reference_id,keyframe_id FROM video_effective_faces WHERE id=$id LIMIT 1");
                command.Parameters.AddWithValue("$id", Record.FaceId);
                long videoId, frameId;
                using (var reader = command.ExecuteReader())
                { if (!reader.Read()) return (Video: (VideoRecord?)null, Frame: (VideoKeyframe?)null, Ordinal: -1); videoId = reader.GetInt64(0); frameId = reader.GetInt64(1); }
                var repository = new VideoRepository(db);
                var frames = repository.GetKeyframes(videoId, existingOnly: false).ToArray();
                var ordinal = Array.FindIndex(frames, frame => frame.Id == frameId);
                return (Video: repository.Get(videoId), Frame: ordinal < 0 ? null : frames[ordinal], Ordinal: ordinal);
            }, cancellationToken);
            if (selected.Video is not null && selected.Frame is not null)
                framePath = await Services.RemoteKeyframeAssets.GetAsync(services, selected.Video, selected.Frame, selected.Ordinal,
                    cancellationToken, prefetch: true) ?? framePath;
        }
        await CropSlots.WaitAsync(cancellationToken);
        try { Thumbnail = await Task.Run(() =>
        {
            if (!File.Exists(framePath)) return null;
            using var stream = services is { ServiceMode: true, RemoteThumbnails: not null } && services.RemoteThumbnails.IsCachePath(framePath)
                ? services.RemoteThumbnails.OpenReadPath(framePath)
                : File.OpenRead(framePath);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var source = decoder.Frames[0];
            var paddingX = Record.Box.Width * .35f;
            var paddingTop = Record.Box.Height * .35f;
            var paddingBottom = Record.Box.Height * .75f;
            var x = Math.Max(0, (int)((Record.Box.X - paddingX) * source.PixelWidth));
            var y = Math.Max(0, (int)((Record.Box.Y - paddingTop) * source.PixelHeight));
            var right = Math.Min(source.PixelWidth, (int)((Record.Box.X + Record.Box.Width + paddingX) * source.PixelWidth));
            var bottom = Math.Min(source.PixelHeight, (int)((Record.Box.Y + Record.Box.Height + paddingBottom) * source.PixelHeight));
            if (right <= x || bottom <= y) return null;
            BitmapSource crop = new CroppedBitmap(source, new Int32Rect(x, y, right - x, bottom - y));
            var scale = Math.Min(1d, 256d / Math.Max(crop.PixelWidth, crop.PixelHeight));
            if (scale < 1) crop = new TransformedBitmap(crop, new ScaleTransform(scale, scale));
            // A CroppedBitmap retains the entire decoded frame. Copy the small crop
            // so a person gallery cannot retain one full frame per face.
            var detached = new WriteableBitmap(crop);
            detached.Freeze();
            return (ImageSource)detached;
        }, cancellationToken); }
        finally { CropSlots.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or HttpRequestException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException or System.Runtime.InteropServices.COMException)
        {
            AppLogger.Warn($"Video face thumbnail unavailable: face={Record.FaceId}; errorType={exception.GetType().Name}");
        }
        finally { IsThumbnailLoading = false; }
    }
}
