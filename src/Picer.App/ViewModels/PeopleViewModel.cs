using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Picer.Core.Data;
using Picer.Core.People;
using Picer.Core.Logging;
using Picer.Core.Vision;
using Picer.Core.Gateway;
using Picer.Core.Indexing;
using Picer.Core.Models;
using Picer.App.Views;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Picer.App.Infrastructure;
using Picer.Core.Security;
using Picer.Core.Video;

namespace Picer.App.ViewModels;

public sealed record FaceModelOption(string ModelVersion, string DisplayName);
public sealed record FaceTrainingHistoryOption(string ArtifactId, string ModelVersion, double ValidationAccuracy, DateTime CreatedUtc, string State, bool CanApply = true)
{
    public string DisplayName => $"{CreatedUtc:yyyy-MM-dd HH:mm} · {ValidationAccuracy:P1} · {State} · {ArtifactId[..Math.Min(12, ArtifactId.Length)]}" +
        (CanApply ? "" : " · 平台历史指标（制品不可用）");
}

public partial class PeopleViewModel : ObservableObject, IDisposable
{
    private readonly ClientServices _services;
    private readonly Dispatcher _peopleDispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<string, TaskCompletionSource<PhotoClassificationFeedback?>> _photoClassificationFeedback = [];
    private bool _disposed;

    private sealed record PhotoClassificationFeedback(long Revision, string SavedMessage, Action? Audit);
    private static long _faceMoveOperationId;
    private readonly PicerDatabase _database;
    private readonly PeopleService _peopleService;
    private readonly VisionAnalysisRepository _repository;
    private readonly VisionAnalysisService? _analysisService;
    private readonly FaceThumbnailService _faceThumbnails;
    private readonly IMediaAssetGateway? _mediaGateway;
    private readonly FaceSuggestionEngine _suggestionEngine;
    private readonly UnknownFaceClusterer _unknownFaceClusterer;
    private readonly string? _unavailableReason;
    private CancellationTokenSource? _analysisCancellation;
    private readonly SemaphoreSlim _analysisGate = new(1, 1);
    private readonly SemaphoreSlim _organizeGate = new(1, 1);
    private readonly SemaphoreSlim _localCropSlots = new(6, 6);
    private readonly SemaphoreSlim _faceMissSlots = new(6, 6);
    // Face crops use a separate adapter/cache, but share the same bounded
    // scheduling rule as media thumbnails so entering a large people group
    // cannot start thousands of decoders at once.

    private bool _viewportQueued;
    private long _viewportRevision;
    private readonly Dictionary<UnassignedFaceViewModel, CancellationTokenSource> _activeThumbnails = new();
    private int[] _displayedVisibleIndices = [];
    private int _displayedPrefetchLastIndex = -1;
    private readonly Services.ThumbnailLookahead _faceLookahead = new();
    private int _warmOffset;
    private bool _warmPaused;
    private long _displayedViewportChangedAt;
    private bool _displayedFacePageActive = true;
    private CancellationTokenSource? _displayedPrefetchCancellation;
    private CancellationTokenSource _displayedThumbnailCancellation = new();
    private CancellationTokenSource? _pageLoadCancellation;
    private CancellationTokenSource? _personLoadCancellation;
    private CancellationTokenSource? _clusterLoadCancellation;
    private CancellationTokenSource? _collectionLoadCancellation;
    private string? _lastOrganizeFingerprint;
    private bool _isLoaded;
    private bool _selectorsLoaded;
    private Task? _backgroundTrainingHistory;
    private Task<GatewayBrowseMetadata>? _startupBrowseMetadata;
    private int _ignoredFaceCount;
    private int _unassignedFaceCount;
    private bool _suppressPersonSelectionLoad;
    private bool _suppressCollectionSelectionCallbacks;
    private int _baselinePublishStarted;
    private readonly SemaphoreSlim _modelSwitchGate = new(1, 1);
    private readonly SemaphoreSlim _selectorLoadGate = new(1, 1);
    private CancellationTokenSource? _modelSwitchCancellation;
    private CancellationTokenSource? _organizeCancellation;
    private long _modelSwitchGeneration;
    private long _personToRestoreAfterModelSwitch;

    public PeopleViewModel(PicerDatabase database, PeopleService peopleService,
        VisionAnalysisRepository repository, VisionAnalysisService? analysisService,
        FaceThumbnailService faceThumbnails, FaceSuggestionEngine suggestionEngine,
        UnknownFaceClusterer unknownFaceClusterer, string? unavailableReason, IMediaAssetGateway? mediaGateway = null, ClientServices? services = null)
    {
        _services = services ?? new();
        _database = database;
        _peopleService = peopleService;
        _repository = repository;
        _analysisService = analysisService;
        _faceThumbnails = faceThumbnails;
        _mediaGateway = mediaGateway;
        _suggestionEngine = suggestionEngine;
        _unknownFaceClusterer = unknownFaceClusterer;
        _unavailableReason = unavailableReason;
        DisplayedFaces.CollectionChanged += OnDisplayedFacesChanged;
        if (_services.SyncClient is { UsesAccountSpace: true } sync)
            WeakEventManager<IndexSyncClient, PhotoClassificationSettlement>.AddHandler(
                sync, nameof(IndexSyncClient.PhotoClassificationSettled), OnPhotoClassificationSettled);
    }

    private sealed record FaceThumbnailResult(string? Path, BitmapImage? Bitmap, bool Retryable = false);

    private static ImageRecord FaceCacheRecord(UnassignedFaceRecord face) =>
        RemoteThumbnailCache.DerivedRecord("face-v1",
            System.Text.Json.JsonSerializer.Serialize(new { face.FaceId, face.ImageId, face.Ordinal, face.Box }));

    private async Task<FaceThumbnailResult> GetFaceThumbnailAsync(UnassignedFaceRecord face, CancellationToken cancellationToken = default, bool prefetch = false, TimeSpan deferMiss = default)
    {
        if (_mediaGateway is not null && _services.ServiceMode)
        {

            try
            {
                var key = FaceCacheRecord(face);
                var legacy = _faceThumbnails.GetCachedPath(face.FaceId);
                var decoded = await Picer.App.Services.ThumbnailBitmapLoader.LoadRemoteAsync(_services.RemoteThumbnails, key,
                    async token =>
                    {
                        if (legacy is not null) return File.OpenRead(legacy);
                        var stream = await _mediaGateway.OpenFaceThumbnailAsync(face.FaceId, cancellationToken: token).ConfigureAwait(false);
                        if (stream is null) AppLogger.Warn("Remote face thumbnail missing from source response");
                        return stream;
                    }, cancellationToken, prefetch, deferMiss, _faceMissSlots).ConfigureAwait(false);
                if (decoded is not null && legacy is not null)
                    try { File.Delete(legacy); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return new(null, decoded, decoded is null);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException)
            {
                AppLogger.Warn($"Remote face thumbnail failed; errorType={exception.GetType().Name}; status={(exception as HttpRequestException)?.StatusCode}");
                return new(null, null, exception is IOException or HttpRequestException
                {
                    StatusCode: null or HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                });
            }

        }
        await _localCropSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return new(await _faceThumbnails.GetOrCreateAsync(face, cancellationToken).ConfigureAwait(false), null); }
        finally { _localCropSlots.Release(); }
    }

    public ObservableCollection<PersonSummary> People { get; } = [];
    public ObservableCollection<UnassignedFaceViewModel> UnassignedFaces { get; } = [];
    public ObservableCollection<UnassignedFaceViewModel> AssignedFaces { get; } = [];
    public ObservableCollection<CandidateClusterViewModel> CandidateClusters { get; } = [];
    public ObservableCollection<SuggestedPersonGroupViewModel> SuggestedPersonGroups { get; } = [];
    public ObservableCollection<UnassignedFaceViewModel> SelectedClusterFaces { get; } = [];
    public ObservableCollection<UnassignedFaceViewModel> DisplayedFaces { get; } = [];
    public ObservableCollection<VideoFaceItemViewModel> PersonVideoFaces { get; } = [];
    public ObservableCollection<string> FaceModelVersions { get; } = [];
    public ObservableCollection<FaceModelOption> FaceModelOptions { get; } = [];
    public ObservableCollection<FaceTrainingHistoryOption> TrainingHistoryOptions { get; } = [];

    [ObservableProperty] private PersonSummary? _selectedPerson;
    [ObservableProperty] private PersonSummary? _candidateTargetPerson;
    [ObservableProperty] private UnassignedFaceViewModel? _selectedFace;
    [ObservableProperty] private CandidateClusterViewModel? _selectedCandidateCluster;
    [ObservableProperty] private SuggestedPersonGroupViewModel? _selectedSuggestedPersonGroup;
    [ObservableProperty] private UnassignedFaceViewModel? _selectedClusterFace;
    [ObservableProperty] private UnassignedFaceViewModel? _selectedDisplayedFace;
    [ObservableProperty] private string _displayedFacesTitle = "选择左侧分类查看人脸";
    [ObservableProperty] private string _classificationHistory = "";

    private async Task RefreshClassificationHistoryAsync(CancellationToken token = default)
    {
        var generation = Interlocked.Increment(ref _historyGeneration);
        if (!_services.ServiceMode || _services.SyncClient is not { UsesAccountSpace: true })
        {
            ClassificationHistory = "";
            return;
        }
        try
        {
            var text = await Task.Run(() =>
            {
                using var db = _database.OpenReadOnlyConnection();
                var pending = db.GetFaceClassificationQueueCounts().Pending;
                var audit = db.ReadFaceOperationAudit();
                return pending == 0 && audit.History == 0 && audit.ArchivedDuplicates == 0 ? "" : $"分类操作待提交 {pending} 条 · {audit.Summary}";
            }, token);
            if (!token.IsCancellationRequested && generation == Volatile.Read(ref _historyGeneration))
                ClassificationHistory = text;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (generation == Volatile.Read(ref _historyGeneration))
                ClassificationHistory = "分类历史暂不可用，请刷新";
            AppLogger.Warn($"Face operation history unavailable; type={error.GetType().Name}");
        }
    }

    private long _historyGeneration;
    [ObservableProperty] private string _unassignedSummary = "待处理人脸";
    public DisplayedFaceCollectionKind DisplayedCollectionKind { get; private set; }
    [ObservableProperty] private string _newPersonName = "";
    [ObservableProperty] private string _statusText = "人物分析尚未开始";
    [ObservableProperty] private string _trainingResultText = "训练制品：尚未应用";
    [ObservableProperty] private string _facePartitionSummary = "人脸分区：正在校验…";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _showOrganizeProgress;
    [ObservableProperty] private string _organizeProgressText = "尚未运行自动归类";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelAnalysisCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportLocalTrainingArtifactCommand))]
    private bool _isAnalyzing;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OrganizeButtonText))]
    [NotifyCanExecuteChangedFor(nameof(OrganizeFacesCommand))]
    private bool _isOrganizing;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FaceModelSpaceText))]
    [NotifyPropertyChangedFor(nameof(PeoplePaneTitle))]
    // The import is only offered once a model space is selected; the page sets the selection
    // after it finished loading, so the command must re-evaluate when it changes.
    [NotifyCanExecuteChangedFor(nameof(ImportLocalTrainingArtifactCommand))]
    private string? _selectedFaceModelVersion;
    [ObservableProperty] private FaceModelOption? _selectedFaceModelOption;
    [ObservableProperty] private FaceTrainingHistoryOption? _selectedTrainingHistory;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FaceModelSpaceText))]
    [NotifyPropertyChangedFor(nameof(PeoplePaneTitle))]
    private FaceTrainingHistoryOption? _appliedTrainingHistory;

    partial void OnSelectedFaceModelVersionChanged(string? value)
    {
        AppLogger.Info($"People model selection changed: version={value ?? "<null>"}; loaded={_isLoaded}");
        if (!_isLoaded || string.IsNullOrWhiteSpace(value)) return;
        var generation = Interlocked.Increment(ref _modelSwitchGeneration);
        var cancellation = new CancellationTokenSource();
        Interlocked.Exchange(ref _modelSwitchCancellation, cancellation)?.Cancel();
        _personToRestoreAfterModelSwitch = SelectedPerson?.Id ?? 0;
        ResetModelSpaceForSwitch(value);
        _ = SwitchFaceModelAsync(value, generation, cancellation);
    }

    private void ResetModelSpaceForSwitch(string modelVersion)
    {
        AppLogger.Info($"People model switch reset: target={modelVersion}; cancelPreviousLoads=true");
        // Cancel every presentation load from the previous model before
        // clearing its collections. Otherwise an old named-person/candidate
        // task can finish later and repopulate the new model's pane.
        _pageLoadCancellation?.Cancel();
        _personLoadCancellation?.Cancel();
        _clusterLoadCancellation?.Cancel();
        _collectionLoadCancellation?.Cancel();
        // An automatic-organize pass started while the old model was visible
        // must not finish later and repopulate the newly selected model's
        // presentation.  The explicit organize command can be run again once
        // the new space is loaded.
        _organizeCancellation?.Cancel();
        // Do not leave the previous model's faces actionable while its
        // replacement is loading.  Clearing only the presentation collections
        // keeps the database untouched and makes a rapid second switch safe.
        SelectedPerson = null;
        SelectedCandidateCluster = null;
        SelectedSuggestedPersonGroup = null;
        SelectedFace = null;
        SelectedClusterFace = null;
        SelectedDisplayedFace = null;
        DisplayedFaces.Clear();
        AssignedFaces.Clear();
        SelectedClusterFaces.Clear();
        PersonVideoFaces.Clear();
        UnassignedFaces.Clear();
        CandidateClusters.Clear();
        SuggestedPersonGroups.Clear();
        TrainingHistoryOptions.Clear();
        DisplayedCollectionKind = DisplayedFaceCollectionKind.None;
        UnassignedSummary = $"正在切换到 {GetFaceModelDisplayName(modelVersion)}…";
        FacePartitionSummary = "正在加载新的模型空间…";
        DisplayedFacesTitle = "正在加载模型空间";
        StatusText = $"正在切换到 {GetFaceModelDisplayName(modelVersion)}，旧分类已暂时隐藏…";
        IsLoading = true;
    }

    partial void OnSelectedFaceModelOptionChanged(FaceModelOption? value)
    {
        AppLogger.Info($"People model option changed: option={value?.ModelVersion ?? "<null>"}; display={value?.DisplayName ?? "<null>"}");
        if (value is not null && !string.Equals(SelectedFaceModelVersion, value.ModelVersion, StringComparison.Ordinal))
            SelectedFaceModelVersion = value.ModelVersion;
        // The option may be restored with the same version value; notify the
        // computed status text explicitly so it cannot remain at “未选择”.
        OnPropertyChanged(nameof(FaceModelSpaceText));
        OnPropertyChanged(nameof(PeoplePaneTitle));
    }

    partial void OnSelectedTrainingHistoryChanged(FaceTrainingHistoryOption? value)
    {
        OnPropertyChanged(nameof(TrainingHistoryText));
        OnPropertyChanged(nameof(FaceModelSpaceText));
        OnPropertyChanged(nameof(PeoplePaneTitle));
    }

    public string TrainingHistoryText => SelectedTrainingHistory is null
        ? "未选择历史模型"
        : $"历史准确率 {SelectedTrainingHistory.ValidationAccuracy:P1} · {SelectedTrainingHistory.ModelVersion}";

    public string FaceModelSpaceText => string.IsNullOrWhiteSpace(SelectedFaceModelVersion)
        ? "模型空间：未选择"
        : $"模型空间：{GetFaceModelDisplayName(SelectedFaceModelVersion)} · 版本 {SelectedFaceModelVersion} · " +
          (AppliedTrainingHistory is null ? "暂无已应用制品" : $"已应用 {AppliedTrainingHistory.ValidationAccuracy:P1}") +
          "（自动归类独立；已命名/不分类共享）";

    public string PeoplePaneTitle => $"人物分类 · {CurrentClassificationModelLabel()}";

    public string OrganizeButtonText => IsOrganizing ? "自动归类进行中…" : "更新自动归类";

    // Remote (photo space) mode runs detection on the index service; the service stores the
    // faces in the space and this mirror receives them through metadata synchronization.
    private IImageFaceAnalyzer? RemoteFaceAnalyzer => _analysisService is null ? AppServices.RemoteFaceAnalyzer : null;

    public bool IsModelAvailable => _analysisService is not null || RemoteFaceAnalyzer is not null;
    public PersonRecord? FindByName(string name) => _peopleService.FindByName(name);
    public PersonQueryMention? FindMention(string query) => _peopleService.FindMention(query);

    public Task RefreshSharedIdentityAsync() => _isLoaded ? RefreshAsync() : Task.CompletedTask;

    internal void UseStartupBrowseMetadata(Task<GatewayBrowseMetadata> metadata)
    {
        if (!_selectorsLoaded) _startupBrowseMetadata = metadata;
    }

    /// <summary>
    /// Loads face model selectors before cold mirror synchronization competes
    /// for SQLite. The large face lists stay lazy until the people page opens.
    /// </summary>
    public async Task PrepareSelectorsAsync(bool refresh = false)
    {
        if (_selectorsLoaded && !refresh) return;
        await _selectorLoadGate.WaitAsync();
        try
        {
            if (_selectorsLoaded && !refresh) return;
            var started = Stopwatch.StartNew();
            var browseMetadata = refresh ? null : _startupBrowseMetadata;
            _startupBrowseMetadata = null;
            IReadOnlyList<(string Version, int Count)> versionCounts = _services.ServiceMode
                ? (await (browseMetadata ?? _services.Gateway.GetBrowseMetadataAsync())).FaceModelVersions
                    .Select(value => (value.ModelVersion, value.Count)).ToArray()
                : await UiWork.ReadSnapshotAsync("People.ModelOptions", _database, connection =>
                    new VisionAnalysisRepository(connection).GetFaceModelVersionCounts());
            var insight = versionCounts.Where(value => IsInsightModelVersion(value.Version))
                .OrderByDescending(value => value.Count).ThenBy(value => value.Version)
                .FirstOrDefault();
            var modelVersions = new[] { string.IsNullOrWhiteSpace(insight.Version) ? "insightface-arcface" : insight.Version };
            FaceModelVersions.Clear();
            FaceModelOptions.Clear();
            foreach (var version in modelVersions)
            {
                FaceModelVersions.Add(version);
                FaceModelOptions.Add(new FaceModelOption(version, GetFaceModelDisplayName(version)));
            }
            var selectedVersion = FaceModelVersions.FirstOrDefault();
            SelectedFaceModelVersion = selectedVersion;
            SelectedFaceModelOption = FaceModelOptions.FirstOrDefault(value => value.ModelVersion == selectedVersion);
            _selectorsLoaded = true;
            AppLogger.Info($"People selector options ready: models={FaceModelOptions.Count}; histories={TrainingHistoryOptions.Count}; elapsedMs={started.ElapsedMilliseconds}");
        }
        catch (Exception exception)
        {
            StatusText = "人脸模型选项加载失败；打开人物页后会自动重试";
            AppLogger.Error("People selector preparation failed", exception);
        }
        finally { _selectorLoadGate.Release(); }
    }

    public async Task InitializePageAsync()
    {
        if (_isLoaded || IsLoading) return;
        var initializationTimer = Stopwatch.StartNew();
        IsLoading = true;
        StatusText = "正在加载人物分类…";
        await PrepareSelectorsAsync();
        if (!_selectorsLoaded)
        {
            IsLoading = false;
            return;
        }
        // Publish the model-space selector before loading thousands of face
        // rows/thumbnails. The page can render and accept a model choice
        // immediately; the expensive face refresh continues asynchronously.
        _isLoaded = true;
        IsLoading = false;
        StatusText = "模型空间已加载，正在后台加载人物分类数据…";
        AppLogger.Info($"People model options ready: count={FaceModelOptions.Count}; elapsedMs={initializationTimer.ElapsedMilliseconds}");
        await RefreshAsync();
        ScheduleTrainingHistoryRefresh();
        if (_services.ServiceMode)
        {
            // Remote browsing is a read of the service's authoritative index.
            // Do not use this device's optional mirror to decide whether to
            // upload a training snapshot or trigger a remote reclassification.
            StatusText = "人物数据已从照片空间索引加载";
            AppLogger.Info("People page initialization completed from service index; skipped local mirror training and organize checks");
            return;
        }
        _ = PublishEvaluationSnapshotAsync();

        var summary = await UiWork.ReadSnapshotAsync("People.Summary", _database, reader => new VisionAnalysisRepository(reader).GetSummary());
        if (summary.CompletedImages == 0 || IsAnalyzing) return;
        StatusText = "已显示人物分类，正在后台更新自动归类…";
        var fingerprint = await UiWork.ReadSnapshotAsync("People.OrganizeFingerprint", _database, GetOrganizeFingerprint);
        if (string.Equals(fingerprint, _lastOrganizeFingerprint, StringComparison.Ordinal))
        {
            StatusText = "人物界面已刷新；自动归类参数和模型没有变化，跳过重复计算";
            return;
        }
        await OrganizeFacesAsync();
        _lastOrganizeFingerprint = await UiWork.ReadSnapshotAsync("People.OrganizeFingerprint", _database, GetOrganizeFingerprint);
    }

    private static string GetFaceModelDisplayName(string version)
    {
        var normalized = version.Trim().ToLowerInvariant();
        if (normalized.StartsWith("adaptive:", StringComparison.Ordinal))
            return "自适应 YuNet + SFace";
        if (normalized.Contains("sface", StringComparison.Ordinal))
            return "SFace";
        if (normalized is "insightface-arcface" or "insightface")
            return "InsightFace";
        if (normalized == "arcface") return "ArcFace";
        if (normalized == "adaface") return "AdaFace";
        if (normalized == "arcface-paddle") return "ArcFace Paddle";
        if (normalized == "facex-zoo") return "FaceX-Zoo";
        return version.Replace('_', ' ').Replace('-', ' ');
    }

    private static bool IsInsightModelVersion(string? version) =>
        version?.Contains("insightface", StringComparison.OrdinalIgnoreCase) == true;

    private string CurrentClassificationModelLabel()
    {
        var version = SelectedFaceModelVersion;
        if (string.IsNullOrWhiteSpace(version)) return "模型未选择";
        var accuracy = AppliedTrainingHistory is { ModelVersion: var selected }
                       && string.Equals(selected, version, StringComparison.OrdinalIgnoreCase)
            ? $" · 当前制品准确率 {AppliedTrainingHistory.ValidationAccuracy:P1}" : " · 暂无已应用制品";
        return $"模型 {GetFaceModelDisplayName(version)} ({version}){accuracy}";
    }

    private async Task SwitchFaceModelAsync(string modelVersion, long generation, CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        var gateAcquired = false;
        try
        {
            // This workflow updates WPF-bound properties and commands. Keep
            // the continuation on the dispatcher thread; ConfigureAwait(false)
            // here causes OrganizeFacesAsync to raise CanExecuteChanged from a
            // worker thread and leaves the previous model rendered.
            await _modelSwitchGate.WaitAsync(cancellationToken);
            gateAcquired = true;
            if (generation != Volatile.Read(ref _modelSwitchGeneration) ||
                !string.Equals(SelectedFaceModelVersion, modelVersion, StringComparison.OrdinalIgnoreCase)) return;
            StatusText = $"正在检查 {GetFaceModelDisplayName(modelVersion)} 的人脸向量覆盖率…";
            // History is independent from local vector coverage. Do not block
            // switching the face space on the platform archive: a remote
            // archive can be slow/unreachable while the mirrored index is
            // already fully usable. The history task updates the combo box
            // when it completes, while the model-specific faces continue
            // loading immediately.
            var historyTask = LoadTrainingHistoryAsync(modelVersion);
            var (sourceModel, sourceCount, targetCount, targetEmbeddings, missingCount) = await UiWork.ReadSnapshotAsync("People.ModelCoverage", _database, connection =>
            {
                var versionCounts = new VisionAnalysisRepository(connection).GetFaceModelVersionCounts();
                var source = versionCounts.Where(value => !string.Equals(value.Version, modelVersion, StringComparison.OrdinalIgnoreCase))
                    .Select(value => (Version: value.Version, Count: value.Count))
                    // 必须先选择覆盖率最高的人脸框来源；自适应版本只有在覆盖率
                    // 相当时才优先，否则会把完整的 8000+ 张脸误缩成少量自适应记录。
                    .OrderByDescending(value => value.Count)
                    .ThenByDescending(value => value.Version.StartsWith("adaptive:", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
                var targetCount = versionCounts.FirstOrDefault(value =>
                    string.Equals(value.Version, modelVersion, StringComparison.OrdinalIgnoreCase)).Count;
                var targetEmbeddings = new VisionAnalysisRepository(connection).GetFaceEmbeddingCount(modelVersion);
                var missing = targetCount == 0
                    ? source.Count
                    : Math.Max(0, targetCount - targetEmbeddings);
                return (source.Version, source.Count, targetCount, targetEmbeddings, missing);
            });
            AppLogger.Info($"Face model switch coverage: model={modelVersion}; source={sourceModel}/{sourceCount}; target={targetEmbeddings}/{targetCount}; missing={missingCount}");

            // A model space is a view over its own persisted vectors and
            // workflow records.  It must not depend on another model's
            // detector count merely to become visible.  In particular, a
            // remote mirror can legitimately contain InsightFace vectors
            // while its SFace/YuNet source rows are still being refreshed.
            // The old source-count guard made a valid model switch silently
            // abort and left the previous (usually SFace) faces on screen.

            // Different detectors legitimately produce different face counts
            // (InsightFace does not have to match YuNet/SFace's 10k boxes).
            // Comparing targetCount with the source detector count made every
            // page entry rebuild the same partial target index forever. Once
            // the target model has persisted vectors, keep them and do not
            // rerun an expensive backfill on every navigation.
            // Publish the selected model's people/queue before any optional
            // vector backfill. This keeps the page responsive even when the
            // first switch has to generate missing embeddings.
            await RefreshAsync(loadFaces: false);
            _ = ShowUnassignedFacesCoreAsync(collapseBursts: false);
            // The page is now usable. Keep the progress text visible while a
            // missing-vector backfill completes, but do not disable the face
            // controls for that background maintenance work.
            if (generation == Volatile.Read(ref _modelSwitchGeneration)) IsLoading = false;
            if (missingCount > 0)
            {
                StatusText = $"正在后台生成 {GetFaceModelDisplayName(modelVersion)} 向量：已有 {targetEmbeddings}/{targetCount}，待补齐 {missingCount}…";
                var endpoint = ResolveTrainingEndpoint();
                if (string.IsNullOrWhiteSpace(endpoint)) { StatusText = "InsightFace 向量缺失且向量服务端点未配置；当前仍显示已索引人脸，但不能生成推荐，请配置统一模型平台后重试"; return; }

                using var platform = _services.CreateTrainingSubmissionService();
                var service = new RemoteFaceVectorBackfillService(_repository, platform,
                    (source, target, values) => UiWork.RunDatabaseAsync(
                        $"FaceVectorBackfill.Save.{target}",
                        () => _repository.SaveBackfilledEmbeddings(source, target, values)));
                var result = await service.RunAsync(sourceModel, modelVersion,
                    new Progress<FaceVectorBackfillProgress>(value =>
                    {
                        if (!cancellationToken.IsCancellationRequested)
                            StatusText = $"正在生成 {GetFaceModelDisplayName(modelVersion)} 向量：{value.Completed}/{value.Total}，成功 {value.Analyzed}，失败 {value.Failed}";
                    }), cancellationToken);
                if (!result.Completed)
                {
                    StatusText = $"{GetFaceModelDisplayName(modelVersion)} 向量生成未完成：失败 {result.Failed} 条，请修复服务后重试";
                    return;
                }
                StatusText = result.Failed == 0
                    ? $"{GetFaceModelDisplayName(modelVersion)} 向量补齐完成：{result.Analyzed}/{result.Total}，正在加载独立分类…"
                    : $"{GetFaceModelDisplayName(modelVersion)} 向量补齐未完成：成功 {result.Analyzed}，失败 {result.Failed}；已停止切换，请修复后重试";
                if (result.Failed > 0) return;
            }
            // 每个模型空间必须独立显示已经持久化的建议和待命名组，不能沿用其他模型空间的结果。
            // Do not rebuild automatic classification on every ComboBox
            // change.  That operation is expensive, mutates workflow data,
            // and held the switch gate long enough for a second switch to
            // appear as "Insight selected, SFace still shown".  Explicit
            // "更新自动归类" remains the only entry point that rebuilds it.
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _modelSwitchGeneration)) return;
            if (generation != Volatile.Read(ref _modelSwitchGeneration)) return;
            var restorePersonId = Interlocked.Exchange(ref _personToRestoreAfterModelSwitch, 0);
            if (restorePersonId > 0 && generation == Volatile.Read(ref _modelSwitchGeneration))
            {
                var restored = People.FirstOrDefault(person => person.Id == restorePersonId);
                if (restored is not null) SelectedPerson = restored;
            }
            // The archive request is deliberately best-effort. If it is still
            // in flight, keep the newly loaded faces visible and let it fill
            // the artifact list later instead of making the page appear stuck.
            if (historyTask.IsCompleted)
                await historyTask;
            StatusText = $"已切换到 {GetFaceModelDisplayName(modelVersion)}；自动归类结果独立显示，已命名/不分类仍共享";
            AppLogger.Info($"Face model switch completed: model={modelVersion}; displayed={DisplayedFaces.Count}; unassigned={UnassignedFaces.Count}; candidates={CandidateClusters.Count}");
        }
        catch (Exception exception)
        {
            StatusText = $"切换 {GetFaceModelDisplayName(modelVersion)} 失败：{exception.Message}";
            AppLogger.Error($"切换人脸模型空间失败：model={modelVersion}", exception);
        }
        finally
        {
            if (gateAcquired) _modelSwitchGate.Release();
            Interlocked.CompareExchange(ref _modelSwitchCancellation, null, cancellation);
            if (generation == Volatile.Read(ref _modelSwitchGeneration)) IsLoading = false;
            cancellation.Dispose();
        }
    }

    private async Task LoadTrainingHistoryAsync(string modelVersion)
    {
        var requestedGeneration = Volatile.Read(ref _modelSwitchGeneration);
        var aliases = GetModelVersionAliases(modelVersion);
        var history = _services.ServiceMode
            ? (await _services.Gateway.GetPeopleBrowseSnapshotAsync("summary", modelVersion, limit: 1)
                .ConfigureAwait(false)).TrainingHistory
            : await UiWork.ReadSnapshotAsync("People.TrainingHistory", _database, connection => aliases
                .SelectMany(version => new VisionAnalysisRepository(connection).GetFaceTrainingHistory(version))
                .GroupBy(value => value.ArtifactId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray());
        var localEligible = history.Where(value => value.ValidationAccuracy >= .90).ToArray();
        AppLogger.Info($"Face training history local query: model={modelVersion}; aliases={string.Join(',', aliases)}; records={history.Count}; eligible={localEligible.Length}");
        // Publish local history before touching the network.  A slow or
        // unavailable ModelServer must never make a valid local artifact
        // dropdown appear empty during a model switch.
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (requestedGeneration != Volatile.Read(ref _modelSwitchGeneration) ||
                !string.Equals(SelectedFaceModelVersion, modelVersion, StringComparison.OrdinalIgnoreCase))
                return;
            TrainingHistoryOptions.Clear();
            foreach (var value in localEligible)
                TrainingHistoryOptions.Add(new(value.ArtifactId, value.ModelVersion, value.ValidationAccuracy, value.CreatedUtc, value.State));
            SelectedTrainingHistory = TrainingHistoryOptions.FirstOrDefault(value => value.State == "active") ?? TrainingHistoryOptions.FirstOrDefault();
            AppliedTrainingHistory = TrainingHistoryOptions.FirstOrDefault(value => value.State == "active");
        });
        IReadOnlyList<RemoteTrainingHistoryData> remote = [];
        try
        {

            var configuredEndpoint = ResolveTrainingEndpoint();
            var endpoints = new[] { configuredEndpoint }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var remoteRecords = new List<RemoteTrainingHistoryData>();
            foreach (var endpoint in endpoints)
            {
                // A dead configured endpoint must not block the UI; there is no
                // localhost fallback in the unified-service topology.
                using var endpointTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try
                {
                    using var platform = _services.CreateTrainingSubmissionService();
                    remoteRecords = (await Task.WhenAll(aliases.Select(alias => platform.GetTrainingHistoryAsync(alias, endpointTimeout.Token)))
                            .ConfigureAwait(false)).SelectMany(value => value).ToList();
                }
                catch (Exception endpointException)
                {
                    AppLogger.Warn($"读取训练历史端点失败：endpoint={endpoint}; error={endpointException.Message}");
                    remoteRecords.Clear();
                }
                if (remoteRecords.Count > 0) break;
            }
            AppLogger.Info($"Face training history endpoint query: model={modelVersion}; aliases={string.Join(',', aliases)}; records={remoteRecords.Count}");
            remote = remoteRecords.GroupBy(value => value.ArtifactId ?? $"{value.ModelVersion}:{value.CreatedUtc:o}", StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).ToArray();
        }
        catch (Exception exception) { AppLogger.Warn($"加载平台训练历史失败：{exception.Message}"); }
        var remoteOptions = new List<FaceTrainingHistoryOption>();
        var remoteCandidates = remote.Where(value => (value.Status.Equals("completed", StringComparison.OrdinalIgnoreCase)
                     || value.Status.Equals("applied", StringComparison.OrdinalIgnoreCase)
                     || value.Status.Equals("knowledge", StringComparison.OrdinalIgnoreCase))
                     && value.ValidationAccuracy >= .90).ToArray();
        // List metadata immediately. Download and validate only the selected
        // artifact at application time, never every historical artifact here.
        foreach (var value in remoteCandidates)
        {
            var displayArtifactId = string.IsNullOrWhiteSpace(value.ArtifactId)
                ? $"history:{value.ModelVersion}:{value.CreatedUtc:yyyyMMddHHmmss}"
                : value.ArtifactId;
            remoteOptions.Add(new(displayArtifactId, value.ModelVersion, value.ValidationAccuracy!.Value,
                value.CreatedUtc, value.Status, CanApply: !string.IsNullOrWhiteSpace(value.ArtifactId)));
        }
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (requestedGeneration != Volatile.Read(ref _modelSwitchGeneration) ||
                !string.Equals(SelectedFaceModelVersion, modelVersion, StringComparison.OrdinalIgnoreCase))
                return;
            TrainingHistoryOptions.Clear();
            foreach (var value in localEligible)
                TrainingHistoryOptions.Add(new(value.ArtifactId, value.ModelVersion, value.ValidationAccuracy, value.CreatedUtc, value.State));
            // Small synthetic multi-model baseline probes are not user training
            // versions and must not appear as selectable history.
            foreach (var value in remoteOptions
                         .Where(value => !TrainingHistoryOptions.Any(item => string.Equals(item.ArtifactId, value.ArtifactId, StringComparison.OrdinalIgnoreCase))))
            {
                TrainingHistoryOptions.Add(value);
            }
            SelectedTrainingHistory = TrainingHistoryOptions.FirstOrDefault(value => value.State == "active") ?? TrainingHistoryOptions.FirstOrDefault();
            AppliedTrainingHistory = TrainingHistoryOptions.FirstOrDefault(value => value.State == "active");
        });
        AppLogger.Info($"Face training history loaded: model={modelVersion}; local={history.Count}; remote={remoteOptions.Count}; currentGeneration={Volatile.Read(ref _modelSwitchGeneration)}; requestedGeneration={requestedGeneration}");
    }

    private void ScheduleTrainingHistoryRefresh()
    {
        if (_backgroundTrainingHistory is { IsCompleted: false } || SelectedFaceModelVersion is not { Length: > 0 } model)
            return;
        _backgroundTrainingHistory = LoadTrainingHistoryAsync(model);
        _backgroundTrainingHistory.Forget(exception => AppLogger.Warn($"People training history unavailable; errorType={exception.GetType().Name}"));
    }

    private static IReadOnlyList<string> GetModelVersionAliases(string modelVersion)
        => [modelVersion];

    /// <summary>Resolves the unified model-platform endpoint without requiring
    /// a process-level environment variable. The settings file is the normal
    /// GUI configuration source; the environment variable remains an override
    /// for CI and deployment.</summary>
    private string? ResolveTrainingEndpoint() => _services.TrainingServiceEndpoint;

    private static bool IsSameModelVersion(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task ApplySelectedTrainingAsync()
    {
        if (IsAnalyzing || SelectedTrainingHistory is null) return;
        var selectedHistory = SelectedTrainingHistory;
        var modelVersion = SelectedFaceModelVersion ?? "insightface-arcface";
        if (!IsSameModelVersion(modelVersion, selectedHistory.ModelVersion))
        {
            StatusText = "历史制品的向量模型版本与当前空间不完全一致，已阻止应用";
            return;
        }
        IsAnalyzing = true;
        try
        {
            var baseline = await CaptureTrainingBaselineAsync(modelVersion);
            var artifact = await UiWork.ReadSnapshotAsync("People.TrainingArtifact", _database, reader => new VisionAnalysisRepository(reader).GetFaceTrainingArtifact(selectedHistory.ArtifactId, modelVersion));
            if (artifact is null && selectedHistory.CanApply)
                artifact = await TryGetRemoteArtifactAsync(selectedHistory.ArtifactId);
            if (artifact is null && !selectedHistory.CanApply)
            {
                StatusText = "该平台历史记录仅保留了评估指标，训练制品已不在当前平台，无法直接应用；请按该配方重新提交训练";
                return;
            }
            if (artifact is null) { StatusText = "历史训练制品不存在，无法应用"; return; }
            if (_services.ServiceMode) artifact = artifact with { ArtifactId = selectedHistory.ArtifactId };
            await ApplyTrainedPrototypesAsync(artifact, baseline);
            MarkAppliedArtifactInView(artifact);
            await MarkArtifactAppliedOnPlatformAsync(artifact.ArtifactId);
            _services.QueueImmediateRemoteSync("人物识别制品应用");
            _ = RefreshPendingSummaryAsync();
            TrainingResultText = $"已应用历史模型：{artifact.ModelVersion} · 准确率 {artifact.Metrics.ValidationAccuracy:P1} · 制品 {artifact.ArtifactId}";
            StatusText = $"已应用 {GetFaceModelDisplayName(modelVersion)} 的历史训练版本，分类结果将按该模型空间刷新";
            await RefreshPageAsync();
        }
        catch (Exception exception) { StatusText = $"应用训练制品失败：{exception.Message}"; }
        finally { IsAnalyzing = false; }
    }

    private bool CanImportLocalTrainingArtifact() => !IsAnalyzing && _services.ServiceMode && !string.IsNullOrWhiteSpace(SelectedFaceModelVersion);

    /// <summary>
    /// Applies the active training artifact of the selected model space from this machine's
    /// local index to the photo space. Artifacts trained before the library moved to remote
    /// mode only exist there and have no other way into the space the GUI now reads.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanImportLocalTrainingArtifact))]
    private async Task ImportLocalTrainingArtifactAsync()
    {
        if (!CanImportLocalTrainingArtifact()) return;
        var modelVersion = SelectedFaceModelVersion!;
        var localIndex = Path.Combine(AppPaths.DataRoot, "picer.db");
        if (!File.Exists(localIndex)) { StatusText = "本机索引库不存在，没有可导入的训练制品"; return; }
        IsAnalyzing = true;
        try
        {
            // Opened read-only: the local index may still be this machine's fallback library.
            var local = await Task.Run(() =>
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = localIndex, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                connection.Open();
                return VisionAnalysisRepository.ReadActiveTrainingArtifact(connection, modelVersion);
            });
            if (local is null) { StatusText = $"本机索引库中没有 {modelVersion} 的已应用训练制品"; return; }
            var (artifact, localNames, localSetting) = local.Value;
            // Prototypes reference persons by id. They may only be applied to the photo space
            // when every referenced person exists there under the same id and the same name.
            var spaceNames = await UiWork.ReadSnapshotAsync("People.ImportLocalTrainingPeople", _database,
                reader => new PeopleService(reader).GetAll().ToDictionary(person => person.Id, person => person.DisplayName));
            var mappingDiffers = artifact.Prototypes.Any(prototype =>
                !spaceNames.TryGetValue(prototype.PersonId, out var spaceName) ||
                !localNames.TryGetValue(prototype.PersonId, out var localName) ||
                !string.Equals(spaceName, localName, StringComparison.Ordinal));
            if (mappingDiffers)
            {
                StatusText = "本机索引与照片空间的人物编号或姓名不一致，已阻止导入：不会把原型应用到错误的人物上";
                return;
            }
            var baseline = await CaptureTrainingBaselineAsync(modelVersion);
            // The artifact carries per-person prototypes; the calibrated threshold of the model
            // space is stored separately and must travel with it or suggestions tighten to 0.55.
            // It is stored first: applying the artifact already mirrors the training layer, which
            // then carries both, instead of a second full mirror pass.
            if (localSetting is { } setting)
            {
                var client = _services.SyncClient ?? throw new InvalidOperationException("照片空间连接尚未就绪。");
                await client.SaveFaceModelSettingAsync(_database, setting);
                AppLogger.Info($"已导入人脸模型阈值；model={modelVersion}; threshold={setting.MatchThreshold:0.###}");
            }
            await ApplyTrainedPrototypesAsync(artifact, baseline);
            MarkAppliedArtifactInView(artifact);
            await LoadTrainingHistoryAsync(modelVersion);
            StatusText = $"已将本机训练制品导入照片空间：{artifact.Prototypes.Count} 个人物原型" +
                (localSetting is null ? "" : $"，匹配阈值 {localSetting.MatchThreshold:0.###}") + $" · {modelVersion}";
        }
        catch (Exception exception) { StatusText = $"导入本机训练制品失败：{exception.Message}"; }
        finally { IsAnalyzing = false; }
    }

    private async Task<TrainingArtifactData?> TryGetRemoteArtifactAsync(string artifactId, CancellationToken cancellationToken = default)
    {
        var configuredEndpoint = ResolveTrainingEndpoint();
        var endpoints = new[] { configuredEndpoint }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var endpoint in endpoints)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                using var platform = _services.CreateTrainingSubmissionService();
                var artifact = await platform.GetArtifactAsync(artifactId, timeout.Token).ConfigureAwait(false);
                if (artifact is not null) return artifact;
            }
            catch (Exception exception)
            {
                AppLogger.Warn($"读取训练制品失败：endpoint={endpoint}; artifact={artifactId}; error={exception.Message}");
            }
        }
        return null;
    }

    private async Task MarkArtifactAppliedOnPlatformAsync(string artifactId)
    {
        if (artifactId.Contains(':')) return; // Imported source artifacts retain their own platform provenance.
        var endpoint = ResolveTrainingEndpoint();
        if (string.IsNullOrWhiteSpace(endpoint)) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var submission = _services.CreateTrainingSubmissionService();
        if (!await submission.MarkArtifactAppliedAsync(artifactId, timeout.Token))
            AppLogger.Warn($"本地已应用人脸制品，但平台应用状态未更新；artifact={artifactId}");
    }

    public Task PublishEvaluationSnapshotForPlatformAsync() => PublishEvaluationSnapshotAsync();

    private async Task PublishEvaluationSnapshotAsync()
    {
        if (Interlocked.Exchange(ref _baselinePublishStarted, 1) != 0) return;
        AppLogger.Info("统一基线评估集发布开始");
        try
        {
            var endpoint = ResolveTrainingEndpoint() ?? "";
            if (string.IsNullOrWhiteSpace(endpoint)) { StatusText = "训练平台地址未配置；请由 IndexService/统一模型平台提供训练服务"; return; }

            using var platform = _services.CreateTrainingSubmissionService();
            var snapshot = await UiWork.RunDatabaseAsync(() => new FaceEvaluationSnapshotService(_repository)
                .CreateSnapshot(dataVersion: "face-baseline-v1", algorithmId: "multi-model-baseline"));
            var publishedSnapshot = await platform.GetPublishedEvaluationSnapshotIdAsync();
            if (string.Equals(publishedSnapshot, snapshot.SnapshotId, StringComparison.Ordinal))
            {
                AppLogger.Info($"统一基线评估集指纹未变化，跳过重复上传：snapshot={snapshot.SnapshotId}");
                return;
            }
            var members = await UiWork.ReadSnapshotAsync("People.EvaluationMembers", _database, reader => new FaceEvaluationSnapshotService(new VisionAnalysisRepository(reader)).GetMembers(snapshot.SnapshotId));
            var sources = await UiWork.ReadSnapshotAsync("People.EvaluationSources", _database, reader => new VisionAnalysisRepository(reader).GetFaceSources(snapshot.EmbeddingModelVersion));
            var byFace = sources.ToDictionary(source => source.FaceId);
            var samples = new List<(long FaceId, long PersonId, string Split, string Group, string FaceImageBase64)>();
            var membersToEncode = members.Where(member => member.FaceId is not null)
                .Where(member => byFace.ContainsKey(member.FaceId!.Value)).ToArray();
            var encoded = new System.Collections.Concurrent.ConcurrentBag<(long FaceId, long PersonId, string Split, string Group, string Crop)>();
            var completed = 0;
            await Parallel.ForEachAsync(membersToEncode, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) },
                async (member, cancellationToken) =>
                {
                    var source = byFace[member.FaceId!.Value];
                    var crop = await Task.Run(() => RemoteFaceVectorBackfillService.EncodeCrop(source, cancellationToken), cancellationToken);
                    if (!string.IsNullOrWhiteSpace(crop))
                        encoded.Add((member.FaceId.Value, member.PersonId, member.Partition, member.LeakageGroup, crop));
                    var done = Interlocked.Increment(ref completed);
                    if (done % 250 == 0 || done == membersToEncode.Length)
                        AppLogger.Info($"统一基线评估集裁剪进度：{done}/{membersToEncode.Length}");
                });
            samples.AddRange(encoded.Select(item => (item.FaceId, item.PersonId, item.Split, item.Group, item.Crop)));
            AppLogger.Info($"统一基线评估集已生成：snapshot={snapshot.SnapshotId}; samples={samples.Count}");
            var result = await platform.PublishEvaluationDatasetAsync(snapshot.SnapshotId, samples);
            if (!result.Success) AppLogger.Warn($"统一基线评估集上传失败：{result.Error}");
            else AppLogger.Info($"已发布统一基线评估集：snapshot={snapshot.SnapshotId}; samples={samples.Count}");
        }
        catch (Exception exception) { AppLogger.Warn($"准备统一基线评估集失败：{exception.Message}"); }
    }

    private static string GetOrganizeFingerprint(PicerDatabase database)
    {
        using var command = database.Command("""
            SELECT (SELECT COUNT(*) FROM face_person_assignments WHERE state IN ('confirmed','suggested')),
                   (SELECT COUNT(*) FROM people),
                   (SELECT COUNT(*) FROM face_person_prototypes),
                   (SELECT COALESCE(MAX(updated_utc), '') FROM face_person_prototypes),
                   (SELECT COALESCE(MAX(id), 0) FROM face_action_log),
                   (SELECT COUNT(*) FROM face_person_assignments WHERE state='suggested')
            """);
        using var reader = command.ExecuteReader();
        return reader.Read() ? string.Join('|', Enumerable.Range(0, 6).Select(reader.GetValue)) : "empty";
    }

    private async Task RefreshAsync(bool loadFaces = true)
    {
        _pageLoadCancellation?.Cancel();
        var cancellation = _pageLoadCancellation = new CancellationTokenSource();
        var modelVersion = SelectedFaceModelVersion;
        var showPendingFaces = loadFaces && DisplayedCollectionKind is DisplayedFaceCollectionKind.None or DisplayedFaceCollectionKind.Unassigned;
        GatewayPeopleBrowseSnapshot snapshot;
        long classificationAtRead;
        while (true)
        {
            await _faceClassificationGate.WaitAsync(cancellation.Token);
            _faceClassificationGate.Release();
            classificationAtRead = _faceClassificationSequence;
            var queuedRemovals = await ReadQueuedFaceRemovalsAsync(cancellation.Token);
            snapshot = _services.ServiceMode
                ? await _services.Gateway.GetPeopleBrowseSnapshotAsync(showPendingFaces ? "pending" : "summary",
                    modelVersion, limit: showPendingFaces ? 5000 : 1, cancellationToken: cancellation.Token)
                : await UiWork.ReadSnapshotAsync("People.Refresh", _database, connection =>
                {
                    var reader = new VisionAnalysisRepository(connection);
                    return new GatewayPeopleBrowseSnapshot(
                        new PeopleService(connection).GetAll().ToArray(),
                        showPendingFaces ? reader.GetUnassignedFaces(5000, modelVersion).ToArray() : [],
                        reader.GetCandidateClusters(modelVersion).ToArray(),
                        reader.GetSuggestedPersonGroups(modelVersion).ToArray(),
                        reader.GetFaceWorkQueueCounts(modelVersion),
                        string.IsNullOrWhiteSpace(modelVersion) ? new FacePartitionCounts(0, 0, 0, 0, 0, 0) : reader.GetFacePartitionCounts(modelVersion),
                        reader.GetIgnoredFaceCount(), reader.GetSummary(),
                        string.IsNullOrWhiteSpace(modelVersion) ? [] : reader.GetFaceTrainingHistory(modelVersion));
                }, cancellation.Token);
            if (_services.ServiceMode && _services.SyncClient is { UsesAccountSpace: true })
            {
                var queuedState = await Task.Run(() =>
                {
                    using var reader = _database.OpenIndependentConnection();
                    return reader.GetQueuedFaceRemovalIds();
                }, cancellation.Token);
                queuedRemovals.UnionWith(queuedState);
                if (classificationAtRead == _faceClassificationSequence)
                    _queuedRemovalInView.IntersectWith(queuedState);
                if (queuedRemovals.Count > 0)
                    snapshot = snapshot with
                    {
                        Faces = snapshot.Faces.Where(face => !queuedRemovals.Contains(face.FaceId)).ToArray(),
                        Clusters = snapshot.Clusters.Select(cluster => cluster with
                        {
                            Faces = cluster.Faces.Where(face => !queuedRemovals.Contains(face.FaceId)).ToArray()
                        }).Where(cluster => cluster.Faces.Count >= 2).ToArray(),
                        SuggestedGroups = snapshot.SuggestedGroups.Select(group => group with
                        {
                            Faces = group.Faces.Where(face => !queuedRemovals.Contains(face.FaceId)).ToArray()
                        }).Where(group => group.IsAssignmentConflict || group.Faces.Count > 0).ToArray()
                    };
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (classificationAtRead == _faceClassificationSequence && _pendingFaceClassifications == 0) break;
            AppLogger.Info($"People workflow refresh retried: revisionAtRead={classificationAtRead}; revisionAfterRead={_faceClassificationSequence}; pending={_pendingFaceClassifications}");
        }
        _ignoredFaceCount = snapshot.IgnoredCount;
        _unassignedFaceCount = snapshot.WorkQueue.Unassigned;
        AppLogger.Info($"People refresh snapshot: model={modelVersion}; faces={snapshot.Faces.Count}; candidates={snapshot.Clusters.Count}; suggestedGroups={snapshot.SuggestedGroups.Count}; partition={snapshot.Partition.Total}/{snapshot.Partition.Ignored}/{snapshot.Partition.Named}/{snapshot.Partition.Suggested}/{snapshot.Partition.Candidate}/{snapshot.Partition.Unassigned}");

        var displayedKind = DisplayedCollectionKind;
        var selectedPersonId = SelectedPerson?.Id;
        var keepPerson = loadFaces && displayedKind == DisplayedFaceCollectionKind.NamedPerson
            && selectedPersonId.HasValue && snapshot.People.Any(person => person.Id == selectedPersonId);
        var keepPending = loadFaces && displayedKind == DisplayedFaceCollectionKind.Unassigned;
        var keepIgnored = displayedKind == DisplayedFaceCollectionKind.Ignored;
        var selectedCluster = SelectedCandidateCluster;
        var selectedSuggestedGroup = SelectedSuggestedPersonGroup;
        var suggestedGroups = snapshot.SuggestedGroups.Any(group => group.IsAssignmentConflict)
            ? snapshot.SuggestedGroups
            : snapshot.SuggestedGroups.Prepend(new SuggestedPersonGroupRecord(0, "冲突人脸", [], IsAssignmentConflict: true)).ToArray();
        var snapshotCluster = snapshot.Clusters.FirstOrDefault(value => value.Id == selectedCluster?.Record.Id);
        var snapshotGroup = suggestedGroups.FirstOrDefault(value => value.PersonId == selectedSuggestedGroup?.Record.PersonId);
        if (selectedCluster is not null || selectedSuggestedGroup is not null)
        {
            AppLogger.Info($"People workflow refresh: revision={classificationAtRead}; view={displayedKind}; cluster={selectedCluster?.Record.Id}; candidateBefore={selectedCluster?.FaceCount}; candidateFromSnapshot={snapshotCluster?.Faces.Count ?? 0}; suggestedBefore={selectedSuggestedGroup?.FaceCount}; suggestedFromSnapshot={snapshotGroup?.Faces.Count ?? 0}");
        }
        var keepCluster = loadFaces && displayedKind == DisplayedFaceCollectionKind.CandidateCluster
            && selectedCluster is not null && SameFaces(selectedCluster.Faces, snapshotCluster?.Faces);
        var keepGroup = loadFaces && displayedKind == DisplayedFaceCollectionKind.SuggestedGroup
            && selectedSuggestedGroup is not null
            && (snapshotGroup is null || snapshotGroup.PersonName == selectedSuggestedGroup.Record.PersonName)
            && SameFaces(selectedSuggestedGroup.Faces, snapshotGroup?.Faces);

        SelectedPerson = null;
        if (!keepCluster) SelectedCandidateCluster = null;
        if (!keepGroup) SelectedSuggestedPersonGroup = null;
        SelectedFace = null;
        if (!keepCluster && !keepGroup && !keepPerson)
        {
            _personLoadCancellation?.Cancel();
            _clusterLoadCancellation?.Cancel();
            _collectionLoadCancellation?.Cancel();
            SelectedClusterFace = null;
            if (!keepPending && !keepIgnored)
            {
                SelectedDisplayedFace = null;
                DisplayedFaces.Clear();
            }
            AssignedFaces.Clear();
            PersonVideoFaces.Clear();
            SelectedClusterFaces.Clear();
        }
        var people = snapshot.People;
        if (!People.SequenceEqual(people))
        {
            People.Clear();
            foreach (var person in people) People.Add(person);
        }
        if (keepCluster)
        {
            foreach (var item in CandidateClusters.Where(item => item != selectedCluster).ToArray())
                CandidateClusters.Remove(item);
        }
        else CandidateClusters.Clear();
        foreach (var cluster in snapshot.Clusters)
        {
            if (keepCluster && cluster.Id == selectedCluster!.Record.Id) continue;
            var item = new CandidateClusterViewModel(cluster)
            {
                RepresentativeThumbnailPath = cluster.Faces.FirstOrDefault() is { } representative
                    ? _services.ServiceMode ? null : _faceThumbnails.GetCachedPath(representative.FaceId)
                    : null
            };
            CandidateClusters.Add(item);
        }
        if (keepGroup)
        {
            foreach (var item in SuggestedPersonGroups.Where(item => item != selectedSuggestedGroup).ToArray())
                SuggestedPersonGroups.Remove(item);
        }
        else SuggestedPersonGroups.Clear();
        foreach (var group in suggestedGroups)
        {
            if (keepGroup && group.PersonId == selectedSuggestedGroup!.Record.PersonId) continue;
            SuggestedPersonGroups.Add(new SuggestedPersonGroupViewModel(group));
        }
        UnassignedSummary = $"待处理人脸 · {snapshot.WorkQueue.Total}（待确认 {snapshot.WorkQueue.Suggested} / 待命名 {snapshot.WorkQueue.Candidate} / 待分类 {snapshot.WorkQueue.Unassigned}）";
        _ = RefreshClassificationHistoryAsync(cancellation.Token);
        FacePartitionSummary = $"人脸分区 · 总 {snapshot.Partition.Total} = 不分类 {snapshot.Partition.Ignored} + 已命名 {snapshot.Partition.Named} + 待确认 {snapshot.Partition.Suggested} + 待命名 {snapshot.Partition.Candidate} + 待分类 {snapshot.Partition.Unassigned}";
        if (!snapshot.Partition.IsConserved)
            AppLogger.Error($"人脸分区数量不守恒：model={modelVersion}; total={snapshot.Partition.Total}; ignored={snapshot.Partition.Ignored}; named={snapshot.Partition.Named}; suggested={snapshot.Partition.Suggested}; candidate={snapshot.Partition.Candidate}; unassigned={snapshot.Partition.Unassigned}");
        var summary = snapshot.Summary;
        StatusText = _unavailableReason ??
            $"已分析 {summary.CompletedImages}/{summary.TotalImages} 张照片，发现 {summary.FaceCount} 张人脸，失败 {summary.FailedImages} 张";
        ProgressValue = summary.TotalImages == 0 ? 0 : summary.CompletedImages * 100d / summary.TotalImages;
        var restoredPerson = selectedPersonId is long personId ? People.FirstOrDefault(value => value.Id == personId) : null;
        var restoredCluster = selectedCluster is null ? null
            : CandidateClusters.FirstOrDefault(value => value.Record.Id == selectedCluster.Record.Id);
        var restoredSuggestedGroup = selectedSuggestedGroup is null ? null
            : SuggestedPersonGroups.FirstOrDefault(value => value.Record.PersonId == selectedSuggestedGroup.Record.PersonId);
        if (loadFaces && displayedKind == DisplayedFaceCollectionKind.CandidateCluster
            && selectedCluster is not null && restoredCluster is null)
        {
            restoredCluster = new CandidateClusterViewModel(selectedCluster.Record with { Faces = [] });
            CandidateClusters.Add(restoredCluster);
        }
        if (loadFaces && displayedKind == DisplayedFaceCollectionKind.SuggestedGroup
            && selectedSuggestedGroup is not null && restoredSuggestedGroup is null)
        {
            restoredSuggestedGroup = new SuggestedPersonGroupViewModel(selectedSuggestedGroup.Record with { Faces = [] });
            SuggestedPersonGroups.Add(restoredSuggestedGroup);
        }
        if (restoredPerson is not null && keepPerson)
        {
            _personLoadCancellation?.Cancel();
            _personLoadCancellation?.Dispose();
            _personLoadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            _suppressPersonSelectionLoad = true;
            try { SelectedPerson = restoredPerson; }
            finally { _suppressPersonSelectionLoad = false; }
            await LoadPersonFacesAsync(restoredPerson, _personLoadCancellation.Token, preserveDisplayed: true);
        }
        else if (restoredPerson is not null) SelectedPerson = restoredPerson;
        else if (restoredSuggestedGroup is not null) SelectedSuggestedPersonGroup = restoredSuggestedGroup;
        else if (restoredCluster is not null) SelectedCandidateCluster = restoredCluster;
        else if (displayedKind == DisplayedFaceCollectionKind.Ignored) await ShowIgnoredFacesAsync();
        else if (showPendingFaces && displayedKind is DisplayedFaceCollectionKind.None or DisplayedFaceCollectionKind.Unassigned)
            await ShowUnassignedFacesCoreAsync(collapseBursts: true, snapshot);

        static bool SameFaces(IReadOnlyList<UnassignedFaceRecord> current, IReadOnlyList<UnassignedFaceRecord>? incoming)
            => current.SequenceEqual(incoming ?? []);
    }

    [RelayCommand]
    private async Task RefreshPageAsync()
    {
        var started = Stopwatch.GetTimestamp();
        StartThumbnailTiming(started, "refresh");
        StatusText = "正在同步人物界面…";
        try { await RefreshAsync(); }
        catch (OperationCanceledException) { return; }
        catch (Exception exception)
        {
            AppLogger.Error("People refresh failed", exception);
            StatusText = "人物界面刷新失败，请重试";
            return;
        }
        ScheduleTrainingHistoryRefresh();
        OnPropertyChanged(nameof(FaceModelSpaceText));
        StatusText = $"UI 已同步：{People.Count} 位人物，{CandidateClusters.Count} 个候选组，" +
            $"{_unassignedFaceCount} 张待分类，{_ignoredFaceCount} 张不分类";
        AppLogger.Info($"GUI data timing; page=people; stage=refresh-completed; count={DisplayedFaces.Count}; elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
    }

    [RelayCommand(CanExecute = nameof(CanAnalyzeAll))]
    private async Task AnalyzeAllAsync() => await ProcessNewPhotosAsync();

    /// <summary>Re-runs face detection for one user-selected photo, bypassing the completed-result cache.</summary>
    public async Task<int> DetectSinglePhotoAsync(ImageRecord image)
    {
        await _analysisGate.WaitAsync();
        var analyzer = _analysisService is null ? RemoteFaceAnalyzer : null;
        if (_analysisService is null && analyzer is null)
        {
            _analysisGate.Release();
            throw new InvalidOperationException(_unavailableReason ?? "人脸模型不可用");
        }
        if (image.Status != ImageStatus.Active)
        {
            _analysisGate.Release();
            throw new InvalidOperationException("照片当前不可用，无法检测人脸");
        }
        if (analyzer is not null && !string.Equals(SelectedFaceModelVersion, analyzer.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            _analysisGate.Release();
            throw new InvalidOperationException($"当前连接只支持模型空间 {analyzer.ModelVersion}，请先切换到该模型空间");
        }

        _analysisCancellation = new CancellationTokenSource();
        IsAnalyzing = true;
        CancelAnalysisCommand.NotifyCanExecuteChanged();
        var token = _analysisCancellation.Token;
        var count = 0;
        try
        {
            StatusText = $"正在重新检测 {Path.GetFileName(image.Path)} 的人脸…";
            if (_analysisService is not null)
            {
                var result = await _analysisService.AnalyzeSingleAsync(image, token);
                count = result.Faces.Count;
            }
            else
            {
                try
                {
                    var result = await analyzer!.AnalyzeAsync(image, token);
                    token.ThrowIfCancellationRequested();
                    count = result.Faces.Count;
                    await UiWork.RunDatabaseAsync("People.SingleAnalysis.Save", () =>
                        _repository.SaveServiceCompleted(image, analyzer, count), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    await UiWork.RunDatabaseAsync("People.SingleAnalysis.Failure", () =>
                        _repository.SaveFailure(image, analyzer!, exception is FaceImageInputException input
                            ? input.ErrorCode : exception.GetType().Name), token);
                    throw;
                }

                // The service has already persisted the face rows. Pull its authoritative face state
                // back into the photo-space mirror so the People tab and face thumbnails agree.
                try
                {
                    await _services.SyncRemoteMirrorAsync(token, requireMetadataSync: true);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    AppLogger.Warn($"Single photo face result saved remotely but mirror refresh failed; imageId={image.Id}; error={exception.GetType().Name}");
                    StatusText = "服务端已完成检测；本机人物页刷新失败，请稍后点“刷新”";
                    return count;
                }
            }

            if (_isLoaded) await RefreshAsync();
            StatusText = $"单张照片重新检测完成：发现 {count} 张人脸";
            AppLogger.Info($"Single photo face reanalysis completed; imageId={image.Id}; model={analyzer?.ModelVersion ?? SelectedFaceModelVersion}; faces={count}");
            return count;
        }
        finally
        {
            _analysisCancellation.Dispose();
            _analysisCancellation = null;
            IsAnalyzing = false;
            CancelAnalysisCommand.NotifyCanExecuteChanged();
            _analysisGate.Release();
        }
    }

    public async Task ProcessNewPhotosAsync()
    {
        using var operation = AppLogger.BeginOperation("people.analyze-and-organize");
        await _analysisGate.WaitAsync();
        var remoteAnalyzer = RemoteFaceAnalyzer;
        if (_analysisService is null && remoteAnalyzer is null)
        {
            StatusText = _unavailableReason ?? "人脸模型不可用";
            _analysisGate.Release();
            return;
        }
        // Remote detection is bound to one model space (the one the service runs). Analyzing
        // while another space is selected would add faces the user cannot see here.
        if (_analysisService is null && !string.Equals(SelectedFaceModelVersion, remoteAnalyzer!.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            StatusText = $"远程人物分析只作用于模型空间 {remoteAnalyzer.ModelVersion}；请先在人物页切换到该模型空间";
            _analysisGate.Release();
            return;
        }

        _analysisCancellation = new CancellationTokenSource();
        IsAnalyzing = true;
        CancelAnalysisCommand.NotifyCanExecuteChanged();
        try
        {
            var images = await UiWork.ReadSnapshotAsync("People.AnalysisImages", _database, reader => reader.GetImages(includeMissing: false), _analysisCancellation.Token);
            var progress = new Progress<(int Completed, int Total)>(value =>
            {
                ProgressValue = value.Total == 0 ? 0 : value.Completed * 100d / value.Total;
                StatusText = $"正在分析人物：{value.Completed}/{value.Total}";
            });
            if (_analysisService is not null)
            {
                var result = await _analysisService.AnalyzeAsync(images, progress, _analysisCancellation.Token);
                await OrganizeFacesAsync(_analysisCancellation.Token);
                StatusText = $"人物分析和自动归类完成：新增 {result.Analyzed}，缓存跳过 {result.Skipped}，失败 {result.Failed}";
            }
            else
            {
                await AnalyzeThroughServiceAsync(images, remoteAnalyzer!, progress, _analysisCancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
            operation.Cancel("user-canceled");
            StatusText = "人物分析已取消，已完成结果仍然有效";
        }
        catch (Exception exception)
        {
            operation.Fail(exception);
            StatusText = $"人物自动归类失败：{exception.Message}";
        }
        finally
        {
            _analysisCancellation.Dispose();
            _analysisCancellation = null;
            IsAnalyzing = false;
            _analysisGate.Release();
        }
    }

    private bool CanAnalyzeAll() => !IsAnalyzing && (_analysisService is not null || RemoteFaceAnalyzer is not null);

    private async Task AnalyzeThroughServiceAsync(IReadOnlyList<ImageRecord> images, IImageFaceAnalyzer analyzer,
        IProgress<(int Completed, int Total)> progress, CancellationToken cancellationToken)
    {
        var token = cancellationToken;
        // Photos that already have a face in this model space are left alone: the goal is to
        // cover the gaps (never analyzed, or analyzed only in another model space).
        var withFaces = await UiWork.ReadSnapshotAsync("People.ServiceAnalysis.HasFaces", _database,
            reader => new VisionAnalysisRepository(reader).GetImageIdsWithFaces(analyzer.ModelVersion), token);
        var failedImages = await UiWork.ReadSnapshotAsync("People.ServiceAnalysis.RetryFailures", _database,
            reader => new VisionAnalysisRepository(reader).GetFailedImageIds(analyzer.AnalyzerName, analyzer.ModelVersion), token);
        var pending = images.Where(image => !withFaces.Contains(image.Id) || failedImages.Contains(image.Id)).ToArray();
        var needsAnalysis = await UiWork.ReadSnapshotAsync("People.ServiceAnalysis.Eligibility", _database, reader =>
        {
            var repository = new VisionAnalysisRepository(reader);
            return pending.Where(image => !repository.IsCurrent(image, analyzer.AnalyzerName, analyzer.ModelVersion)).ToArray();
        }, token);
        int analyzed = 0, skipped = pending.Length - needsAnalysis.Length, failed = 0, completed = skipped, consecutiveFailures = 0;
        var successfulServiceWrites = 0;
        var writesIncludedInMirrorRefresh = 0;
        var lastMirrorRefreshTicks = Stopwatch.GetTimestamp();
        var mirrorRefreshSucceeded = false;
        Task<bool>? mirrorRefreshTask = null;
        progress.Report((completed, pending.Length));
        string? firstFailure = null;
        async Task<bool> RefreshMirrorSafelyAsync(CancellationToken syncToken)
        {
            try
            {
                await _services.SyncRemoteMirrorAsync(syncToken, requireMetadataSync: true);
                AppLogger.Info($"Remote face-analysis mirror checkpoint completed; serverWrites={writesIncludedInMirrorRefresh}");
                return true;
            }
            catch (Exception exception)
            {
                AppLogger.Warn($"Remote face-analysis mirror checkpoint deferred; serverWrites={writesIncludedInMirrorRefresh}; errorType={exception.GetType().Name}");
                return false;
            }
        }

        void ScheduleMirrorCheckpointIfDue()
        {
            if (mirrorRefreshTask is { IsCompleted: false }) return;
            var elapsed = Stopwatch.GetElapsedTime(lastMirrorRefreshTicks);
            if (successfulServiceWrites - writesIncludedInMirrorRefresh < 25 && elapsed < TimeSpan.FromSeconds(30)) return;
            writesIncludedInMirrorRefresh = successfulServiceWrites;
            lastMirrorRefreshTicks = Stopwatch.GetTimestamp();
            mirrorRefreshSucceeded = false;
            mirrorRefreshTask = RefreshMirrorSafelyAsync(token);
        }

        try
        {
            foreach (var image in needsAnalysis)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var result = await analyzer.AnalyzeAsync(image, token);
                    // The IndexService commits detections before returning the successful response.
                    successfulServiceWrites++;
                    ScheduleMirrorCheckpointIfDue();
                    token.ThrowIfCancellationRequested();
                    var count = result.Faces.Count;
                    await UiWork.RunDatabaseAsync("People.ServiceAnalysis.Save", () => _repository.SaveServiceCompleted(image, analyzer, count), token);
                    analyzed++;
                    consecutiveFailures = 0;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // Persist only the exception type; messages may carry paths or service details.
                    await UiWork.RunDatabaseAsync("People.ServiceAnalysis.Failure",
                        () => _repository.SaveFailure(image, analyzer, exception is FaceImageInputException input ? input.ErrorCode : exception.GetType().Name), token);
                    failed++;
                    firstFailure ??= exception.Message;
                    // A service that rejects every request (authorization, model offline) must
                    // not turn into thousands of identical failures.
                    if (exception is FaceImageInputException) consecutiveFailures = 0;
                    else if (++consecutiveFailures >= 5)
                        throw new InvalidOperationException("人脸服务连续拒绝分析请求，已停止：" + firstFailure);
                }
                completed++;
                progress?.Report((completed, pending.Length));
            }
        }
        finally
        {
            if (successfulServiceWrites > 0)
            {
                if (mirrorRefreshTask is not null)
                    mirrorRefreshSucceeded = await mirrorRefreshTask;
                if (!mirrorRefreshSucceeded || writesIncludedInMirrorRefresh < successfulServiceWrites)
                {
                    // A canceled/failed analysis must still leave a bounded chance to pull
                    // committed server results into the optional local mirror.
                    using var finalSync = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    writesIncludedInMirrorRefresh = successfulServiceWrites;
                    mirrorRefreshSucceeded = await RefreshMirrorSafelyAsync(finalSync.Token);
                }
                AppLogger.Info($"Remote face-analysis mirror final state; serverWrites={successfulServiceWrites}; synchronized={mirrorRefreshSucceeded}");
                if (!mirrorRefreshSucceeded)
                    AppServices.QueueRemoteMirrorReconciliation("remote face analysis mirror lagging");
            }
        }

        var summary = $"远程人物分析完成：新分析 {analyzed}，跳过 {skipped}，失败 {failed}";
        await OrganizeFacesAsync(token);
        summary += "；" + StatusText;
        AppLogger.Info($"Remote people analysis finished; model={analyzer.ModelVersion}; analyzed={analyzed}; skipped={skipped}; failed={failed}");
        StatusText = summary;
    }

    [RelayCommand]
    private async Task BackfillInsightFaceAsync()
    {
        if (IsAnalyzing) return;
        var endpoint = ResolveTrainingEndpoint() ?? "";
        if (string.IsNullOrWhiteSpace(endpoint)) { StatusText = "训练平台地址未配置；请由 IndexService/统一模型平台提供训练服务"; return; }

        IsAnalyzing = true;
        try
        {
            using var platform = _services.CreateTrainingSubmissionService();
            var available = await platform.GetAvailableAlgorithmsAsync();
            if (!available.Any(model => model.Available && model.ModelVersion == "insightface-arcface"))
            {
                StatusText = "InsightFace 尚未就绪，未启动补齐";
                return;
            }
            var service = new RemoteFaceVectorBackfillService(_repository, platform,
                (source, target, values) => UiWork.RunDatabaseAsync(
                    $"FaceVectorBackfill.Save.{target}",
                    () => _repository.SaveBackfilledEmbeddings(source, target, values)));
            var sourceModel = _repository.GetFaceModelVersions()
                .Select(model => (Version: model, Count: _repository.GetFaceSources(model).Count))
                .OrderByDescending(value => value.Count)
                .ThenByDescending(value => value.Version.StartsWith("adaptive:", StringComparison.OrdinalIgnoreCase))
                .Select(value => value.Version)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(sourceModel))
            {
                StatusText = "索引中没有可用于裁剪的人脸向量";
                return;
            }
            var result = await service.RunAsync(sourceModel, "insightface-arcface",
                new Progress<FaceVectorBackfillProgress>(value => StatusText = $"正在补齐 InsightFace 向量：{value.Completed}/{value.Total}，成功 {value.Analyzed}，失败 {value.Failed}"));
            StatusText = result.Completed
                ? $"InsightFace 向量补齐完成：{result.Analyzed}/{result.Total}"
                : $"InsightFace 向量补齐未完成：成功 {result.Analyzed}，失败 {result.Failed}，可重试";
        }
        catch (Exception exception)
        {
            StatusText = $"InsightFace 向量补齐失败：{exception.Message}";
            AppLogger.Error("InsightFace 向量补齐失败", exception);
        }
        finally { IsAnalyzing = false; }
    }

    [RelayCommand(CanExecute = nameof(CanCancelAnalysis))]
    private void CancelAnalysis() => _analysisCancellation?.Cancel();

    private bool CanCancelAnalysis() => IsAnalyzing && _analysisCancellation is not null;

    [RelayCommand]
    private async Task StartTrainingAsync()
    {
        var eligibility = await UiWork.ReadSnapshotAsync("People.TrainingEligibility", _database, reader => FaceTrainingSnapshotService.CheckEligibility(reader));
        if (eligibility.PositiveFaceCount < 2) { StatusText = "至少需要确认 2 张人脸才能开始训练"; return; }
        IsAnalyzing = true;
        try
        {
            var trainingModelVersion = SelectedFaceModelVersion ?? "sface";
            var baseline = await CaptureTrainingBaselineAsync(trainingModelVersion);
            var snapshot = await UiWork.RunDatabaseAsync(() => FaceTrainingSnapshotService.BuildSnapshot(_database));
            var samples = await UiWork.ReadSnapshotAsync("People.ExtractEmbeddings", _database, reader => ExtractEmbeddings(reader, snapshot.SnapshotId, trainingModelVersion));
            var negativeSamples = await UiWork.ReadSnapshotAsync("People.ExtractNegativeEmbeddings", _database, reader => ExtractNegativeEmbeddings(reader, snapshot.SnapshotId, trainingModelVersion));
            if (samples.Count == 0)
            {
                StatusText = $"{GetFaceModelDisplayName(trainingModelVersion)} 尚无可用于训练的完整向量，请先完成该模型的向量补齐";
                return;
            }
            var actions = await UiWork.ReadSnapshotAsync("People.TrainingActions", _database, reader => FaceActionLogService.GetActions(reader, limit: 100_000)
                .Select(value => new TrainingActionEvidence(value.FaceId, value.PersonId, value.SourcePersonId,
                    value.Action, value.CreatedUtc, value.CoClusteredFaceIds, value.CoClusteredPersonIds,
                    value.ClusterConfidence, value.ModelVersion, value.ErrorType)).ToArray());
            var actionSummary = string.Join("；", actions.GroupBy(value => value.Action, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count()).Select(group => $"{group.Key}={group.Count()}"));
            var endpoint = ResolveTrainingEndpoint() ?? "";
            if (string.IsNullOrWhiteSpace(endpoint)) { StatusText = "训练平台地址未配置；请由 IndexService/统一模型平台提供训练服务"; return; }

            using var submission = _services.CreateTrainingSubmissionService();
            var availableModels = await submission.GetAvailableAlgorithmsAsync();
            var readyModels = availableModels.Where(model => model.Available).ToArray();
            StatusText = readyModels.Length == 0
                ? "训练平台没有可用人脸模型，任务不会阻塞在提交阶段"
                : $"训练平台已就绪 {readyModels.Length} 个模型：{string.Join("、", readyModels.Select(model => model.ModelVersion))}；本次仅训练当前模型空间 {GetFaceModelDisplayName(trainingModelVersion)}，不会自动训练其他模型，向量版本不能混用";
            var agent = new FaceTrainingAgent(submission, (status, token) => SaveTrainingJobAsync(endpoint, status, token));
            var result = await agent.RunAsync(snapshot, samples,
                (attempt, artifact, token) => AnalyzeTrainingFailureAsync(attempt, artifact, .90, actionSummary, token),
                new Progress<string>(text => StatusText = text),
                actions: actions, initialHints: actionSummary, modelVersion: trainingModelVersion, negativeSamples: negativeSamples);
            if (!result.Passed || result.Artifact is null)
            {
                StatusText = $"训练失败：{result.FailureReason}；制品未应用";
                TrainingResultText = result.Artifact is null ? "训练制品：未生成可应用版本" : $"未应用制品：{result.Artifact.ArtifactId}；准确率 {result.Artifact.Metrics.ValidationAccuracy:P1}";
                return;
            }
            var artifact = result.Artifact;
            var historicalBest = await UiWork.ReadSnapshotAsync("People.TrainingBest", _database, reader =>
                new VisionAnalysisRepository(reader).GetBestFaceTrainingValidationAccuracy(trainingModelVersion));
            if (artifact.Metrics.ValidationAccuracy < 0.90 ||
                (historicalBest is double best && artifact.Metrics.ValidationAccuracy <= best + 1e-9))
            {
                var bestText = historicalBest is double value ? $"历史最佳 {value:P1}" : "暂无历史最佳";
                StatusText = $"训练未采用：准确率 {artifact.Metrics.ValidationAccuracy:P1}，{bestText}；必须达到 90% 且严格超过历史最佳";
                TrainingResultText = $"未采用制品：{artifact.ArtifactId}；准确率 {artifact.Metrics.ValidationAccuracy:P1}；当前模型保持历史最佳";
                AppLogger.Warn($"训练制品未采用：model={trainingModelVersion}; artifact={artifact.ArtifactId}; accuracy={artifact.Metrics.ValidationAccuracy:F4}; best={historicalBest?.ToString("F4") ?? "none"}");
                return;
            }
            await ApplyTrainedPrototypesAsync(artifact, baseline);
            MarkAppliedArtifactInView(artifact);
            _services.QueueImmediateRemoteSync("人物识别训练 Agent 制品应用");
            _ = RefreshPendingSummaryAsync();
            await submission.MarkArtifactAppliedAsync(artifact.ArtifactId);
            // Adoption updates the repository asynchronously; refresh the
            // model-scoped history and current people page immediately so
            // the active artifact/version is visible without page navigation.
            await LoadTrainingHistoryAsync(trainingModelVersion);
            await RefreshPageAsync();
            StatusText = $"训练通过并已应用（第 {result.Attempts} 次）：准确率 {artifact.Metrics.ValidationAccuracy:P1}";
            TrainingResultText = $"已应用模型版本：{artifact.ModelVersion}；制品：{artifact.ArtifactId}；评测：准确率 {artifact.Metrics.ValidationAccuracy:P1} / 误识率 {artifact.Metrics.FalseAcceptRate:P2} / 拒识率 {artifact.Metrics.FalseRejectRate:P2}；本轮达到90%的制品 {result.PassedArtifacts?.Count ?? 1} 个" +
                (string.IsNullOrWhiteSpace(result.ExperienceSummary) ? "" : $"；经验总结：{result.ExperienceSummary}");
        }
        catch (Exception exception)
        {
            StatusText = $"训练失败：{exception.Message}";
            AppLogger.Error("训练 Agent 执行失败", exception);
        }
        finally { IsAnalyzing = false; }
    }

    [RelayCommand]
    private async Task RollbackTrainingAsync()
    {
        if (IsAnalyzing) return;
        var modelVersion = SelectedFaceModelVersion ?? "insightface-arcface";
        IsAnalyzing = true;
        try
        {
            var baseline = await CaptureTrainingBaselineAsync(modelVersion);
            var artifact = await UiWork.ReadSnapshotAsync("People.PreviousArtifact", _database, reader =>
                new VisionAnalysisRepository(reader).GetPreviousAgentTrainingArtifact(modelVersion, useStoredIdentity: _services.ServiceMode));
            if (artifact is null)
            {
                StatusText = $"{GetFaceModelDisplayName(modelVersion)} 没有可回退的历史训练版本";
                return;
            }
            await ApplyTrainedPrototypesAsync(artifact, baseline);
            MarkAppliedArtifactInView(artifact);
            await MarkArtifactAppliedOnPlatformAsync(artifact.ArtifactId);
            _services.QueueImmediateRemoteSync("人物识别制品回退");
            _ = RefreshPendingSummaryAsync();
            TrainingResultText = $"已回退到历史制品：{artifact.ArtifactId}；准确率 {artifact.Metrics.ValidationAccuracy:P1}";
            StatusText = $"已回退 {GetFaceModelDisplayName(modelVersion)} 的上一版训练结果，当前模型未改变人工标注";
            await RefreshPageAsync();
        }
        catch (Exception exception)
        {
            StatusText = $"回退训练结果失败：{exception.Message}";
            AppLogger.Error("回退人物训练制品失败", exception);
        }
        finally { IsAnalyzing = false; }
    }

    private async Task RunBaselineEvaluationAsync()
    {
        if (IsAnalyzing) return;
        IsAnalyzing = true;
        try
        {
            var endpoint = ResolveTrainingEndpoint() ?? "";
            if (string.IsNullOrWhiteSpace(endpoint)) { StatusText = "训练平台地址未配置；请由 IndexService/统一模型平台提供训练服务"; return; }

            using var platform = _services.CreateTrainingSubmissionService();
            var available = (await platform.GetAvailableAlgorithmsAsync()).Where(model => model.Available).ToArray();
            if (available.Length == 0)
            {
                StatusText = "基线评估未启动：平台没有可用人脸模型";
                return;
            }
            var sourceModel = await UiWork.ReadSnapshotAsync("People.SourceModel", _database, reader => new VisionAnalysisRepository(reader).GetFaceModelVersions()
                .Select(model => (Version: model, Count: new VisionAnalysisRepository(reader).GetFaceSources(model).Count))
                .OrderByDescending(value => value.Count)
                .ThenByDescending(value => value.Version.StartsWith("adaptive:", StringComparison.OrdinalIgnoreCase))
                .Select(value => value.Version)
                .FirstOrDefault());
            if (string.IsNullOrWhiteSpace(sourceModel))
            {
                StatusText = "基线评估未启动：索引中没有可用于裁剪人脸的模型向量";
                return;
            }

            StatusText = $"正在准备真实评估集：以 {sourceModel} 为人脸框来源…";
            foreach (var model in available.Where(model => !string.Equals(model.ModelVersion, sourceModel, StringComparison.OrdinalIgnoreCase)))
            {
                var target = model.ModelVersion;
                var coverage = await UiWork.ReadSnapshotAsync("People.VectorCoverage", _database, reader => (Source: new VisionAnalysisRepository(reader).GetFaceEmbeddingCount(sourceModel),
                    Target: new VisionAnalysisRepository(reader).GetFaceEmbeddingCount(target)));
                if (coverage.Target < coverage.Source)
                {
                    StatusText = $"正在为基线补齐 {target} 向量…";
                    var backfill = new RemoteFaceVectorBackfillService(_repository, platform,
                        (source, targetModel, values) => UiWork.RunDatabaseAsync(
                            $"FaceVectorBackfill.Save.{targetModel}",
                            () => _repository.SaveBackfilledEmbeddings(source, targetModel, values)));
                    var result = await backfill.RunAsync(sourceModel, target,
                        new Progress<FaceVectorBackfillProgress>(value => StatusText =
                            $"正在为基线补齐 {target} 向量：{value.Completed}/{value.Total}，成功 {value.Analyzed}，失败 {value.Failed}"));
                    if (!result.Completed)
                    {
                        StatusText = $"基线评估已阻止：{target} 向量补齐失败 {result.Failed} 条，请先修复后重试";
                        return;
                    }
                }
            }

            var snapshot = await UiWork.RunDatabaseAsync(() => new FaceEvaluationSnapshotService(_repository)
                .CreateSnapshot(dataVersion: "face-baseline-v1", algorithmId: "multi-model-baseline"));
            var members = await UiWork.ReadSnapshotAsync("People.EvaluationMembers", _database, reader => new FaceEvaluationSnapshotService(new VisionAnalysisRepository(reader)).GetMembers(snapshot.SnapshotId));
            var expected = members.Count(member => member.FaceId is not null);
            var datasets = new Dictionary<string, IReadOnlyList<(long FaceId, long PersonId, float[] Embedding, string Split, string Group)>>();
            foreach (var model in available)
            {
                var samples = await UiWork.ReadSnapshotAsync("People.EvaluationSamples", _database, reader => new VisionAnalysisRepository(reader).GetSnapshotModelSamples(snapshot.SnapshotId, model.ModelVersion));
                if (samples.Count != expected)
                {
                    StatusText = $"基线评估已阻止：{model.ModelVersion} 向量覆盖 {samples.Count}/{expected}，不能用不完整数据冒充基线";
                    return;
                }
                datasets[model.ModelVersion] = samples.Select(sample =>
                    (sample.FaceId, sample.PersonId, sample.Embedding, sample.Split, sample.LeakageGroup)).ToArray();
            }

            StatusText = $"正在提交所有模型基线：{datasets.Count} 个模型、快照 {snapshot.SnapshotId}…";
            var submission = await platform.SubmitBaselineAsync(snapshot, datasets);
            if (submission.Jobs.Count == 0)
            {
                StatusText = $"基线提交失败：{submission.Error ?? "平台未返回任务"}";
                return;
            }
            TrainingResultText = $"基线评估已提交：{submission.Jobs.Count} 个模型；评估编号 {submission.EvaluationId}";
            StatusText = $"基线任务已异步启动（{submission.Jobs.Count} 个模型），可在训练历史中查看结果";
            AppLogger.Info($"已提交真实多模型基线：evaluation={submission.EvaluationId}; snapshot={snapshot.SnapshotId}; models={string.Join(',', datasets.Keys)}");
        }
        catch (Exception exception)
        {
            StatusText = $"基线评估失败：{exception.Message}";
            AppLogger.Error("提交多模型基线评估失败", exception);
        }
        finally { IsAnalyzing = false; }
    }

    private async Task<string?> AnalyzeTrainingFailureAsync(int attempt, TrainingArtifactData artifact, double target, string actionSummary, CancellationToken cancellationToken)
    {
        try
        {
            using var chat = _services.CreateAiChatClient(AiFeatureIds.AiQuestion);
            if (chat is null) return "训练分析模型必须通过 IndexService 配置；当前服务端不可用";
            return await chat.CompleteAsync("你是人脸训练 Agent。基于历史试验记忆提出下一次可执行调整；只输出简短建议，不输出个人信息。",
                $"第{attempt}次未通过。目标准确率={target:P0}，实际={artifact.Metrics.ValidationAccuracy:P2}，误识率={artifact.Metrics.FalseAcceptRate:P2}，拒识率={artifact.Metrics.FalseRejectRate:P2}，样本={artifact.Metrics.TotalSamples}，人物={artifact.Metrics.TotalPersons}。用户操作摘要：{actionSummary}。请结合拒绝、移动和确认日志给出下一次正负样本和阈值策略建议。", 300, cancellationToken);
        }
        catch (Exception exception) { AppLogger.Warn($"智谱训练分析失败：{exception.Message}"); return "智谱分析不可用；增加困难负样本并调整阈值"; }
    }

    private async Task StartTrainingLegacyAsync()
    {
        var eligibility = await UiWork.ReadSnapshotAsync("People.TrainingEligibility", _database, reader => FaceTrainingSnapshotService.CheckEligibility(reader));
        if (eligibility.PositiveFaceCount < 2)
        {
            StatusText = "至少需要确认 2 张人脸才能开始训练";
            return;
        }

        IsAnalyzing = true;
        StatusText = $"正在准备训练数据（{eligibility.PersonCount} 位人物 / {eligibility.PositiveFaceCount} 张已确认人脸）…";
        try
        {
            var trainingModelVersion = SelectedFaceModelVersion ?? "insightface-arcface";
            var baseline = await CaptureTrainingBaselineAsync(trainingModelVersion);
            var snapshot = await UiWork.RunDatabaseAsync(() => FaceTrainingSnapshotService.BuildSnapshot(_database));
            var samples = await UiWork.ReadSnapshotAsync("People.ExtractEmbeddings", _database, reader => ExtractEmbeddings(reader, snapshot.SnapshotId, trainingModelVersion));
            var negativeSamples = await UiWork.ReadSnapshotAsync("People.ExtractNegativeEmbeddings", _database, reader => ExtractNegativeEmbeddings(reader, snapshot.SnapshotId, trainingModelVersion));

            var baseUrl = ResolveTrainingEndpoint() ?? "";
            if (string.IsNullOrWhiteSpace(baseUrl)) { StatusText = "训练平台地址未配置；请由 IndexService/统一模型平台提供训练服务"; return; }
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var modelServerUri)
                || (modelServerUri.Scheme != Uri.UriSchemeHttp && modelServerUri.Scheme != Uri.UriSchemeHttps))
            {
                StatusText = "训练服务地址无效，请重新配对 IndexService";
                return;
            }
            using var submission = _services.CreateTrainingSubmissionService();
            StatusText = $"正在提交训练任务（{samples.Count} 个样本）…";
            var result = await submission.SubmitAsync(snapshot, samples, negativeSamples: negativeSamples);
            if (result.Status == "failed")
            {
                StatusText = $"训练提交失败：{result.Error}";
                AppLogger.Error($"人脸训练提交失败：status={result.Status}; error={result.Error ?? "unknown"}");
                return;
            }

            await SaveTrainingJobAsync(baseUrl, result);
            StatusText = "训练已启动，正在等待完成…";
            var monitorStarted = Stopwatch.StartNew();
            var previousStatus = result;
            while (monitorStarted.Elapsed < TimeSpan.FromMinutes(2))
            {
                await Task.Delay(TimeSpan.FromSeconds(previousStatus.Status == "recoverable" ? 5 : 1));
                var status = await submission.PollAsync(result.JobId);
                if (status != previousStatus) await SaveTrainingJobAsync(baseUrl, status);
                previousStatus = status;
                if (status.Status == "completed" && status.ArtifactId is not null)
                {
                    var artifact = await submission.GetArtifactAsync(status.ArtifactId);
                    if (artifact is not null)
                    {
                        const double minimumTrainingAccuracy = 0.90;
                        if (artifact.Metrics.ValidationAccuracy < minimumTrainingAccuracy ||
                            artifact.Metrics.FalseAcceptRate > 0.01 || artifact.Metrics.FalseRejectRate > 0.10)
                        {
                            StatusText = $"训练未通过联合门禁：准确率 {artifact.Metrics.ValidationAccuracy:P1} / 误识率 {artifact.Metrics.FalseAcceptRate:P2} / 拒识率 {artifact.Metrics.FalseRejectRate:P2}；制品未应用";
                            TrainingResultText = $"未应用模型版本：{artifact.ModelVersion}；制品：{artifact.ArtifactId}；评测准确率 {artifact.Metrics.ValidationAccuracy:P1} / 误识率 {artifact.Metrics.FalseAcceptRate:P2} / 拒识率 {artifact.Metrics.FalseRejectRate:P2}";
                            AppLogger.Warn($"人脸训练未通过准确率门禁：accuracy={artifact.Metrics.ValidationAccuracy:F3}; required={minimumTrainingAccuracy:F2}; artifact={artifact.ArtifactId}");
                            break;
                        }
                        if (!await submission.VerifyArtifactAsync(artifact))
                        {
                            StatusText = "训练制品签名校验失败，已阻止应用。";
                            AppLogger.Error("训练制品签名校验失败，已阻止应用");
                            break;
                        }
                        await ApplyTrainedPrototypesAsync(artifact, baseline);
                        MarkAppliedArtifactInView(artifact);
                        _services.QueueImmediateRemoteSync("人物识别训练制品应用");
                        _ = RefreshPendingSummaryAsync();
                        // Keep platform adoption and the local model-scoped
                        // history synchronized for this direct submission path.
                        await submission.MarkArtifactAppliedAsync(artifact.ArtifactId);
                        await LoadTrainingHistoryAsync(artifact.ModelVersion);
                        SelectedTrainingHistory = TrainingHistoryOptions.FirstOrDefault(value =>
                            string.Equals(value.ArtifactId, artifact.ArtifactId, StringComparison.OrdinalIgnoreCase));
                        await RefreshPageAsync();
                        StatusText = $"训练完成并已自动应用：准确率 {(artifact.Metrics.ValidationAccuracy * 100):F1}%，" +
                                     $"误识率 {(artifact.Metrics.FalseAcceptRate * 100):F2}%，" +
                                     $"拒识率 {(artifact.Metrics.FalseRejectRate * 100):F2}%，" +
                                     $"{artifact.Prototypes.Count} 位人物原型已更新";
                        TrainingResultText = $"已应用模型版本：{artifact.ModelVersion}；制品：{artifact.ArtifactId}；" +
                                             $"评测：准确率 {(artifact.Metrics.ValidationAccuracy * 100):F1}% / " +
                                             $"误识率 {(artifact.Metrics.FalseAcceptRate * 100):F2}% / " +
                                             $"拒识率 {(artifact.Metrics.FalseRejectRate * 100):F2}%";
                        AppLogger.Info($"人脸训练完成并已应用：{artifact.ArtifactId} acc={artifact.Metrics.ValidationAccuracy:F3} far={artifact.Metrics.FalseAcceptRate:F3}");
                    }
                    break;
                }
                if (status.Status == "failed" || status.Status == "canceled")
                {
                    StatusText = $"训练{status.Status}：{status.Error ?? "无详细信息"}";
                    break;
                }
                StatusText = status.Status == "recoverable" ? "暂时无法查询训练进度，正在重试原任务"
                    : $"训练进行中：{status.Stage ?? status.Status} {status.Progress}%（已等待 {monitorStarted.Elapsed.TotalSeconds:F0} 秒）";
            }
            if (!TrainingJobStateMachine.IsTerminal(previousStatus.Status))
                StatusText = "原训练仍在等待结果，已保存任务编号";
        }
        catch (Exception exception)
        {
            StatusText = $"训练失败：{exception.Message}";
            AppLogger.Error("人脸训练提交失败", exception);
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    private Task SaveTrainingJobAsync(string endpoint, TrainingSubmissionResult result, CancellationToken token = default) =>
        UiWork.RunDatabaseAsync("People.TrainingJob", () =>
        {
            using var connection = _database.OpenIndependentConnection();
            new VisionAnalysisRepository(connection).UpsertTrainingJob(result.JobId, endpoint, result.Status,
                result.Stage ?? result.Status, result.Status == "completed" ? 100 : result.Progress, result.ArtifactId, result.Error);
        }, token);

    private static List<(long FaceId, long PersonId, float[] Embedding, string Split)> ExtractEmbeddings(PicerDatabase database, long snapshotId, string modelVersion)
    {
        var results = new List<(long, long, float[], string)>();
        using var cmd = database.Command("""
            SELECT DISTINCT target.id, m.person_id, m.split, target.embedding
            FROM face_snapshot_members m
            JOIN detected_faces source ON source.id = m.face_id
            JOIN detected_faces target ON target.image_id=source.image_id
                AND target.ordinal=source.ordinal AND target.model_version=$model
            WHERE m.snapshot_id = $s AND target.embedding IS NOT NULL
            """);
        cmd.Parameters.AddWithValue("$s", snapshotId);
        cmd.Parameters.AddWithValue("$model", modelVersion);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var blob = (byte[])reader.GetValue(3);
            var embedding = new float[blob.Length / 4];
            Buffer.BlockCopy(blob, 0, embedding, 0, blob.Length);
            results.Add((reader.GetInt64(0), reader.GetInt64(1), embedding, reader.GetString(2)));
        }
        return results;
    }

    private static List<TrainingNegativeSample> ExtractNegativeEmbeddings(PicerDatabase database, long snapshotId, string modelVersion)
    {
        var results = new List<TrainingNegativeSample>();
        using var cmd = database.Command("""
            SELECT r.face_id,r.person_id,r.split,target.embedding
            FROM face_snapshot_rejections r
            JOIN detected_faces source ON source.id=r.face_id
            JOIN detected_faces target ON target.image_id=source.image_id
                AND target.ordinal=source.ordinal AND target.model_version=$model
            WHERE r.snapshot_id=$snapshot AND target.embedding IS NOT NULL
            """);
        cmd.Parameters.AddWithValue("$snapshot", snapshotId);
        cmd.Parameters.AddWithValue("$model", modelVersion);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var blob = (byte[])reader.GetValue(3);
            var embedding = new float[blob.Length / sizeof(float)];
            Buffer.BlockCopy(blob, 0, embedding, 0, blob.Length);
            results.Add(new TrainingNegativeSample(reader.GetInt64(0), reader.GetInt64(1), embedding,
                reader.GetString(2), "exclusive"));
        }
        return results;
    }

    private async Task<TrainingApplicationBaseline?> CaptureTrainingBaselineAsync(string modelVersion) => !_services.ServiceMode ? null
        : await UiWork.ReadSnapshotAsync("People.TrainingBaseline", _database, reader => new TrainingApplicationBaseline(
            reader.GetMirrorCheckpoint()?.Epoch ?? throw new InvalidOperationException("mirror_not_ready"),
            new VisionAnalysisRepository(reader).GetActiveFaceAdapterVersion(modelVersion)));

    private async Task ApplyTrainedPrototypesAsync(TrainingArtifactData artifact, TrainingApplicationBaseline? baseline)
    {
        if (_services.ServiceMode)
        {
            var client = _services.SyncClient ?? throw new InvalidOperationException("照片空间连接尚未就绪。");
            await client.ApplyTrainingArtifactAsync(_database, artifact, baseline: baseline);
            await _services.SyncRemoteMirrorAsync(requireMetadataSync: true);
        }
        else await UiWork.RunDatabaseAsync(() => _repository.ApplyAgentTrainingArtifact(artifact));
        AppLogger.Info($"已应用 {artifact.Prototypes.Count} 个训练原型（{artifact.ArtifactId}）");
    }

    private void MarkAppliedArtifactInView(TrainingArtifactData artifact)
    {
        for (var index = 0; index < TrainingHistoryOptions.Count; index++)
        {
            var option = TrainingHistoryOptions[index];
            if (option.State == "active" && string.Equals(option.ModelVersion, artifact.ModelVersion, StringComparison.OrdinalIgnoreCase))
                TrainingHistoryOptions[index] = option with { State = "superseded" };
        }
        var applied = new FaceTrainingHistoryOption(artifact.ArtifactId, artifact.ModelVersion,
            artifact.Metrics.ValidationAccuracy, artifact.CreatedUtc, "active");
        var existingIndex = -1;
        for (var index = 0; index < TrainingHistoryOptions.Count; index++)
            if (string.Equals(TrainingHistoryOptions[index].ArtifactId, artifact.ArtifactId, StringComparison.OrdinalIgnoreCase))
            { existingIndex = index; break; }
        if (existingIndex >= 0) TrainingHistoryOptions[existingIndex] = applied;
        else if (artifact.Metrics.ValidationAccuracy >= 0.90) TrainingHistoryOptions.Insert(0, applied);
        AppliedTrainingHistory = applied;
        SelectedTrainingHistory = applied;
        TrainingResultText = $"当前已应用制品：{artifact.ArtifactId} · {artifact.ModelVersion} · 准确率 {artifact.Metrics.ValidationAccuracy:P1}";
    }

    [RelayCommand]
    private async Task ScanConsistencyAsync()
    {
        StatusText = "正在检查人物归属、人物标签和搜索索引（不训练模型）…";
        try
        {
            var report = await UiWork.RunDatabaseAsync(() => FaceConsistencyService.ScanAndRepair(_database));
            var summary = FaceConsistencyService.BuildTrainingSummary(_database);
            StatusText = $"一致性修复完成：扫描 {report.ScannedImages} 张照片、{report.ScannedFaces} 张人脸；发现 {report.Issues.Count} 项，已修复 {report.Repaired} 项。此操作不训练模型。";
            AppLogger.Info($"人脸一致性报告：{StatusText}\n{summary}");
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            StatusText = $"一致性扫描失败：{exception.Message}";
            AppLogger.Error("人脸一致性扫描失败", exception);
        }
    }

    private async Task CreatePersonAsync()
    {
        AppLogger.Info($"People create-empty invoked; hasName={!string.IsNullOrWhiteSpace(NewPersonName)}");
        if (string.IsNullOrWhiteSpace(NewPersonName))
        {
            StatusText = "请输入人物名称";
            AppLogger.Info("People create-empty stopped because the UI name binding is empty");
            return;
        }
        try
        {
            var name = NewPersonName;
            var person = _services.ServiceMode
                ? await CreateRemotePersonAsync(name, [])
                : await UiWork.RunDatabaseAsync(() => _peopleService.Create(name));
            NewPersonName = "";
            var summary = new PersonSummary(person.Id, person.DisplayName, 0, 0);
            var insertionIndex = 0;
            while (insertionIndex < People.Count &&
                   StringComparer.CurrentCultureIgnoreCase.Compare(People[insertionIndex].DisplayName, summary.DisplayName) < 0)
                insertionIndex++;
            People.Insert(insertionIndex, summary);
            CandidateTargetPerson = summary;
            AppLogger.Info($"People create-empty completed; person={person.Id}; dropdownCount={People.Count}");
            StatusText = $"已创建人物“{person.DisplayName}”";
        }
        catch (Exception exception)
        {
            StatusText = $"创建人物失败：{exception.Message}";
        }
    }

    public Task CreateEmptyPersonFromUiAsync() => CreatePersonAsync();

    public async Task CreatePersonWithFacesAsync(string name, IReadOnlyCollection<UnassignedFaceViewModel> faces)
    {
        if (string.IsNullOrWhiteSpace(name)) { StatusText = "请输入人物名称"; return; }
        var expandedFaces = ExpandOperationFaces(faces).ToArray();
        var sourceByFace = expandedFaces.GroupBy(face => face.FaceId)
            .ToDictionary(group => group.Key, group => group.Select(face => face.Record.SuggestedPersonId).FirstOrDefault());
        var faceIds = expandedFaces.Select(face => face.FaceId).Distinct().ToArray();
        if (faceIds.Length > 0 && await TryQueueClassificationForViewAsync(
            new(faceIds, "create_person", NewPersonName: name.Trim()),
            "已创建人物并归类，可按 Ctrl+Z 撤销人脸归类")) return;
        RemoveFacesFromCurrentView(faceIds);
        StatusText = faceIds.Length == 0 ? "正在创建人物…" : $"正在创建人物并归入 {faceIds.Length} 张人脸…";
        try
        {
            PersonRecord person;
            if (_services.ServiceMode)
            {
                person = await CreateRemotePersonAsync(name, faceIds);
                await UiWork.RunDatabaseAsync("People.AuditCreatedPerson", () => RecordActions(person.Id));
            }
            else
            {
                person = await UiWork.RunDatabaseAsync("People.CreateAndAssignFaces", () =>
                {
                    var created = _peopleService.CreateAndAssignFaces(name, faceIds);
                    RecordActions(created.Id);
                    return created;
                });
            }
            NewPersonName = "";
            await RefreshPeopleDropdownAsync(person.Id);
            _ = RefreshPendingSummaryAsync();
            StatusText = faceIds.Length == 0
                ? $"已创建人物“{person.DisplayName}”"
                : $"已创建人物“{person.DisplayName}”并归入 {faceIds.Length} 张人脸";
        }
        catch (Exception exception)
        {
            AppLogger.Error($"创建人物并归类失败：faceCount={faceIds.Length}", exception);
            await RefreshAsync();
            StatusText = $"创建人物并归类失败，界面已恢复：{exception.Message}";
        }

        void RecordActions(long personId)
        {
            foreach (var faceId in faceIds)
            {
                var predicted = sourceByFace.GetValueOrDefault(faceId);
                AuditFaceAction("create_person", faceId, personId, predicted,
                    predicted is not null && predicted != personId ? "false_positive" : null);
            }
        }
    }

    private Task<PersonRecord> CreateRemotePersonAsync(string name, IReadOnlyCollection<long> faceIds)
    {
        var sync = _services.SyncClient ?? throw new InvalidOperationException("照片空间连接尚未就绪。");
        return sync.CreatePersonAndConfirmFacesAsync(_database, name, faceIds);
    }

    [RelayCommand]
    private async Task OpenSelectedPersonDetailAsync()
    {
        if (SelectedPerson is null) { StatusText = "请先选择一个已命名人物"; return; }
        var window = new PersonDetailWindow(SelectedPerson.Id, _database, _peopleService, _repository)
        {
            Owner = Application.Current.MainWindow
        };
        window.ShowDialog();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task AssignSelectedFaceAsync()
    {
        if (SelectedFace is null || (SelectedPerson is null && SelectedFace.Record.SuggestedPersonId is null))
        {
            StatusText = "请先选择一张未归类人脸和一个人物";
            return;
        }
        var personId = SelectedPerson?.Id ?? SelectedFace.Record.SuggestedPersonId!.Value;
        var personName = SelectedPerson?.DisplayName ?? SelectedFace.Record.SuggestedPersonName!;
        var faceId = SelectedFace.Record.FaceId;
        if (await TryQueueClassificationForViewAsync(new([faceId], "move", personId),
            "已确认所选人脸，可按 Ctrl+Z 撤销")) return;
        try
        {
            await UiWork.RunDatabaseAsync(() => _peopleService.ConfirmFace(faceId, personId));
            await PublishConfirmedFacesAsync([faceId]);
            RemoveFacesFromCurrentView([faceId]);
            _ = RefreshPendingSummaryAsync();
            StatusText = $"已将所选人脸确认为“{personName}”";
        }
        catch (Exception exception)
        {
            StatusText = $"未完成确认：{exception.Message}";
        }
    }

    [RelayCommand]
    private async Task SuggestMatchesAsync()
    {
        try
        {
        StatusText = "正在匹配已命名人物…";
        var result = _services.ServiceMode
            ? (await OrganizeRemoteFacesAsync("suggest")).Suggestions
            : await UiWork.RunDatabaseAsync(() => _suggestionEngine.Suggest(modelVersion: SelectedFaceModelVersion));
        _services.QueueImmediateRemoteSync("人物自动推荐更新");
        _ = RefreshPendingSummaryAsync();
        await RefreshAsync();
        StatusText = $"候选匹配完成：检查 {result.Considered} 张，新增建议 {result.Suggested}；" +
                     $"暂缓：基础阈值 {result.BelowThreshold}、低质量 {result.LowQualityDeferred}、人物歧义 {result.AmbiguousDeferred}、负样本冲突 {result.NegativeConflictDeferred}；" +
                     $"多原型人物 {result.MultiPrototypePeople} 位，负样本原型 {result.NegativeSamples} 个";
        }
        catch (Exception ex) { StatusText = $"人物匹配未完成：{ex.Message}"; }
    }

    [RelayCommand(CanExecute = nameof(CanOrganizeFaces))]
    private async Task OrganizeFacesAsync(CancellationToken cancellationToken = default)
    {
        if (!await _organizeGate.WaitAsync(0, cancellationToken))
        {
            StatusText = "自动归类正在执行，请勿重复点击；当前进度会持续显示";
            ShowOrganizeProgress = true;
            OrganizeProgressText = "已有一个自动归类任务正在执行；本次重复点击已忽略";
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        IsOrganizing = true;
        ShowOrganizeProgress = true;
        using var organizeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Interlocked.Exchange(ref _organizeCancellation, organizeCancellation)?.Cancel();
        cancellationToken = organizeCancellation.Token;
        var organizingModelVersion = SelectedFaceModelVersion;
        try
        {
            if (_services.ServiceMode)
            {
                ProgressValue = 5;
                StatusText = OrganizeProgressText = "正在照片空间整理人物，完成后同步结果…";
                var remote = await OrganizeRemoteFacesAsync("organize", cancellationToken);
                await RefreshAsync();
                ProgressValue = 100;
                StatusText = OrganizeProgressText = $"自动归类完成：新增推荐 {remote.Suggestions.Suggested} 张，待命名 {remote.Clusters.ClusterCount} 组。";
                return;
            }
            ProgressValue = 5;
            StatusText = "正在使用最新标准更新自动归类（1/3：匹配已命名人物，5%）";
            OrganizeProgressText = StatusText;
            var suggestionProgress = new Progress<(int Completed, int Total)>(value =>
            {
                var percent = value.Total == 0 ? 35 : 5 + value.Completed * 30d / value.Total;
                ProgressValue = percent;
                StatusText = $"正在使用最新标准更新自动归类（1/3：匹配已命名人物 {value.Completed}/{value.Total}，{percent:F0}%）";
                OrganizeProgressText = StatusText;
            });
            var suggestions = await UiWork.RunDatabaseAsync("People.AutoOrganize.Suggest",
                () => _suggestionEngine.Suggest(progress: suggestionProgress, modelVersion: organizingModelVersion), cancellationToken);

            ProgressValue = 35;
            StatusText = $"正在使用最新标准更新自动归类（2/3：重建待命名人物组，35%；已检查 {suggestions.Considered} 张脸）";
            OrganizeProgressText = StatusText;
            var clusterProgress = new Progress<(string Stage, int Completed, int Total)>(value =>
            {
                var ratio = value.Total <= 0 ? 0 : Math.Clamp(value.Completed / (double)value.Total, 0, 1);
                var percent = 35 + ratio * 43;
                ProgressValue = percent;
                OrganizeProgressText = $"正在使用最新标准更新自动归类（2/3：{value.Stage} {value.Completed}/{value.Total}，{percent:F0}%）";
                StatusText = OrganizeProgressText;
            });
            var clusters = await UiWork.RunDatabaseAsync("People.AutoOrganize.Cluster",
                () => _unknownFaceClusterer.Rebuild(suggestions.AppliedThreshold, progress: clusterProgress,
                    modelVersion: organizingModelVersion), cancellationToken);
            _services.QueueImmediateRemoteSync("人物自动归类更新");
            _ = RefreshPendingSummaryAsync();

            ProgressValue = 80;
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(SelectedFaceModelVersion, organizingModelVersion, StringComparison.OrdinalIgnoreCase))
                throw new OperationCanceledException(cancellationToken);
            StatusText = $"正在使用最新标准更新自动归类（3/3：同步界面，80%；共 {clusters.ClusterCount} 个候选组）";
            OrganizeProgressText = StatusText;
            await RefreshAsync();
            ProgressValue = 100;
            StatusText = $"自动归类完成（100%）：新增推荐 {suggestions.Suggested} 张，待命名 {clusters.ClusterCount} 组；" +
                         $"暂缓低质量 {suggestions.LowQualityDeferred}、人物歧义 {suggestions.AmbiguousDeferred}、负样本冲突 {suggestions.NegativeConflictDeferred}；" +
                         $"已学习 {suggestions.MultiPrototypePeople} 位多原型人物和 {suggestions.NegativeSamples} 个负样本原型；用时 {stopwatch.Elapsed.TotalSeconds:F1} 秒";
            OrganizeProgressText = StatusText;
            AppLogger.Info($"People.AutoOrganize completed in {stopwatch.ElapsedMilliseconds} ms; " +
                           $"considered={suggestions.Considered}; suggested={suggestions.Suggested}; clusters={clusters.ClusterCount}");
        }
        catch (OperationCanceledException)
        {
            StatusText = "自动归类已取消；已经保存的人工标记不受影响";
            OrganizeProgressText = StatusText;
        }
        catch (Exception exception)
        {
            StatusText = $"自动归类失败：{exception.Message}";
            OrganizeProgressText = StatusText;
            AppLogger.Error("People.AutoOrganize failed", exception);
        }
        finally
        {
            Interlocked.CompareExchange(ref _organizeCancellation, null, organizeCancellation);
            IsOrganizing = false;
            _organizeGate.Release();
        }
    }

    private bool CanOrganizeFaces() => !IsOrganizing;

    [RelayCommand]
    private async Task RejectSuggestionAsync()
    {
        if (SelectedFace is not { } face || face.Record.SuggestedPersonId is not long personId)
        {
            StatusText = "所选人脸没有待确认建议";
            return;
        }
        if (await TryQueueClassificationForViewAsync(new([face.FaceId], "reject", personId),
            "已保存「不是此人」，可按 Ctrl+Z 撤销",
            () => AuditFaceAction("reject", face.FaceId, null, personId, "false_positive"))) return;
        await UiWork.RunDatabaseAsync(() => _peopleService.MarkNotThisPerson(face.Record.FaceId, personId));
        _services.QueueImmediateRemoteSync("人脸拒绝自动推荐");
        _ = RefreshPendingSummaryAsync();
        await RefreshAsync();
        StatusText = "已标记为不是此人，后续自动匹配不会再次给出该建议";
    }

    [RelayCommand]
    private async Task OpenSelectedFacePhotoAsync()
    {
        await OpenFacePhotoAsync(SelectedDisplayedFace ?? SelectedFace ?? SelectedClusterFace);
    }

    public async Task OpenFacePhotoAsync(UnassignedFaceViewModel? face)
    {
        if (face is null)
        {
            StatusText = "请先选择一张人脸";
            return;
        }
        var image = await UiWork.ReadSnapshotAsync("People.Photo", _database, reader => reader.GetImage(face.Record.ImageId));
        if (image is null || !_services.ServiceMode && !File.Exists(image.Path))
        {
            StatusText = "原照片当前不可用";
            return;
        }
        var window = new FaceDetailWindow(image, _repository, _peopleService, face.FaceId)
        {
            Owner = Application.Current.MainWindow
        };
        window.ShowDialog();
        // Opening/closing the original is read-only. Do not rebuild the face
        // collection here: that resets virtualization, scroll offset and the
        // user's current category/position. Mutating face commands perform
        // their own targeted refresh.
        AppLogger.Info($"People face preview closed without refresh; face={face.FaceId}; image={face.Record.ImageId}");
    }

    public async Task MoveFaceToPersonAsync(UnassignedFaceViewModel face, PersonSummary person)
        => await MoveFacesToPersonAsync([face], person);

    public async Task ConfirmAssignmentConflictAsync(UnassignedFaceViewModel face, bool keepManual)
    {
        if (face.Record.ManualPersonId is not long manual || face.Record.SuggestedPersonId is not long suggested
            || face.IsResolvingConflict) return;
        face.IsResolvingConflict = true;
        try
        {
            var change = new FaceClassificationChange([face.FaceId], "resolve_conflict", keepManual ? manual : suggested,
                ExpectedManualPersonId: manual, ExpectedSuggestedPersonId: suggested);
            if (await TryQueueClassificationForViewAsync(change, "已锁定人工标注，可按 Ctrl+Z 撤销")) return;
            if (await TryApplyReversibleClassificationAsync(change) is not > 0)
            {
                StatusText = "当前索引服务尚不支持冲突复核";
                return;
            }
            RemoveFacesFromCurrentView([face.FaceId]);
            StatusText = "已锁定人工标注，可按 Ctrl+Z 撤销";
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"Face conflict resolution failed; errorType={exception.GetType().Name}");
            StatusText = "未能确认冲突人脸，请刷新后重试";
        }
        finally { face.IsResolvingConflict = false; }
    }

    public async Task ConfirmAutomaticSuggestionAsync(UnassignedFaceViewModel face)
    {
        if (face.Record.SuggestedPersonId is not long personId)
        {
            // The suggestion may have been confirmed or withdrawn elsewhere
            // while this virtualized card was still on screen. Remove the stale
            // action immediately and reload the current index state.
            face.IsAutomaticSuggestion = false;
            StatusText = "此人脸的待确认建议已变化，正在刷新列表";
            try { await RefreshAsync(); }
            catch (Exception exception)
            {
                StatusText = $"建议已变化，但列表刷新失败：{exception.Message}";
                AppLogger.Error($"刷新过期的人脸确认卡失败：{face.FaceId}", exception);
            }
            return;
        }
        if (await TryQueueClassificationForViewAsync(new([face.FaceId], "move", personId),
            "已确认该人脸，可按 Ctrl+Z 撤销",
            () => AuditFaceAction("confirm", face.FaceId, personId, personId))) return;
        face.IsAutomaticSuggestion = false;
        if (DisplayedCollectionKind is DisplayedFaceCollectionKind.Unassigned
            or DisplayedFaceCollectionKind.CandidateCluster
            or DisplayedFaceCollectionKind.SuggestedGroup)
            RemoveFacesFromCurrentView([face.FaceId]);
        StatusText = "正在后台保存人工确认…";
        try
        {
            if (await TryApplyReversibleClassificationAsync(new([face.FaceId], "move", personId)) is int)
            {
                await UiWork.RunDatabaseAsync("People.AuditConfirmation", () =>
                    AuditFaceAction("confirm", face.FaceId, personId, personId));
                _ = RefreshPendingSummaryAsync();
                StatusText = "已确认该人脸，可以按 Ctrl+Z 撤销";
                return;
            }
            await UiWork.RunDatabaseAsync("ConfirmAutomaticSuggestion", () =>
            {
                _peopleService.ConfirmFace(face.FaceId, personId);
                AuditFaceAction("confirm", face.FaceId, personId, face.Record.SuggestedPersonId);
            });
        }
        catch (Exception exception)
        {
            face.IsAutomaticSuggestion = true;
            RefreshDisplayedFaces();
            StatusText = $"确认人脸失败：{exception.Message}";
            AppLogger.Error($"确认自动人脸建议失败：{face.FaceId}", exception);
            return;
        }

        try
        {
            await PublishConfirmedFacesAsync([face.FaceId]);
        }
        catch (Exception exception)
        {
            face.IsAutomaticSuggestion = true;
            RefreshDisplayedFaces();
            StatusText = $"本机已记录确认，服务端索引尚未确认：{exception.Message}";
            AppLogger.Error("同步人脸人工确认失败", exception);
            return;
        }

        _ = RefreshPendingSummaryAsync();
        StatusText = "已确认该人脸，后续自动归类会将其作为人物参照";
    }

    private async Task PublishConfirmedFacesAsync(IReadOnlyCollection<long> faceIds)
    {
        if (!_services.ServiceMode)
        {
            _services.QueueImmediateRemoteSync("人脸人工确认");
            return;
        }

        try
        {
            var sync = _services.SyncClient ?? throw new InvalidOperationException("照片空间连接尚未就绪。");
            await sync.PublishFaceAssignmentsAsync(_database, faceIds);
        }
        catch
        {
            _services.QueueImmediateRemoteSync("重试尚未确认的人脸归属");
            throw;
        }
    }

    public async Task RejectAutomaticSuggestionAsync(UnassignedFaceViewModel face)
    {
        if (face.Record.SuggestedPersonId is not long personId) return;
        if (await TryQueueClassificationForViewAsync(new([face.FaceId], "reject", personId),
            "已保存「不是此人」，可按 Ctrl+Z 撤销",
            () => AuditFaceAction("reject", face.FaceId, null, personId, "false_positive"))) return;
        RemoveFacesFromCurrentView([face.FaceId]);
        StatusText = "已从当前人物移除，正在后台保存拒绝标记…";
        try
        {
            await UiWork.RunDatabaseAsync("RejectAutomaticSuggestion", () =>
            {
                _peopleService.MarkNotThisPerson(face.FaceId, personId);
                AuditFaceAction("reject", face.FaceId, null, personId, "false_positive");
            });
            _services.QueueImmediateRemoteSync("人脸自动推荐人工拒绝");
            _ = RefreshPendingSummaryAsync();
            StatusText = "已标记不是此人；请选择正确人物，或保留在待分类";
        }
        catch (Exception exception)
        {
            RefreshDisplayedFaces();
            StatusText = $"拒绝自动建议失败，界面正在恢复：{exception.Message}";
            AppLogger.Error($"拒绝自动人脸建议失败：{face.FaceId}", exception);
        }
    }

    public async Task MoveFacesToPersonAsync(IReadOnlyCollection<UnassignedFaceViewModel> faces, PersonSummary person)
    {
        var operationId = Interlocked.Increment(ref _faceMoveOperationId);
        var stopwatch = Stopwatch.StartNew();
        var expandedFaces = ExpandOperationFaces(faces).ToArray();
        var sourceByFace = expandedFaces.GroupBy(face => face.FaceId)
            .ToDictionary(group => group.Key, group => group.Select(face => face.Record.SuggestedPersonId).FirstOrDefault());
        var faceIds = expandedFaces.Select(face => face.FaceId).Distinct().ToArray();
        if (faceIds.Length == 0) return;
        if (await TryQueueClassificationForViewAsync(new(faceIds, "move", person.Id),
            $"已将 {faceIds.Length} 张人脸归入「{person.DisplayName}」，可按 Ctrl+Z 撤销",
            () =>
            {
                foreach (var id in faceIds)
                    AuditFaceAction("reclassify", id, person.Id, sourceByFace.GetValueOrDefault(id),
                        sourceByFace.GetValueOrDefault(id) is not null ? "false_positive" : null);
            })) return;
        AppLogger.Info($"FaceMove #{operationId}: requested={faceIds.Length}; cluster={SelectedCandidateCluster?.Record.Id}");
        StatusText = $"正在保存 {faceIds.Length} 张人脸的归类，确认后移出列表…";
        try
        {
            var changed = await TryApplyReversibleClassificationAsync(new(faceIds, "move", person.Id));
            if (changed is null)
            {
                var result = await UiWork.RunDatabaseAsync($"FaceMove#{operationId}",
                    () => _peopleService.MoveFaces(faceIds, person.Id));
                await PublishConfirmedFacesAsync(faceIds);
                changed = result.Changed;
            }
            RemoveFacesFromCurrentView(faceIds);
            AppLogger.Info($"FaceMove #{operationId}: saved={changed}; elapsedMs={stopwatch.ElapsedMilliseconds}");
            _ = RefreshPendingSummaryAsync();
            StatusText = $"已归入“{person.DisplayName}”：新移动 {changed} 张，原本已归类 {faceIds.Length - changed} 张";
            await UiWork.RunDatabaseAsync("People.AuditFaceMove", () =>
            {
                foreach (var fid in faceIds)
                    AuditFaceAction("reclassify", fid, person.Id, sourceByFace.GetValueOrDefault(fid),
                        sourceByFace.GetValueOrDefault(fid) is not null ? "false_positive" : null);
            });
            await RefreshPeopleDropdownAsync(person.Id);
        }
        catch (Exception exception)
        {
            AppLogger.Error($"批量移动人脸到人物失败：{string.Join(',', faceIds)}", exception);
            RefreshDisplayedFaces();
            StatusText = $"移动到“{person.DisplayName}”失败，界面正在恢复：{exception.Message}";
        }
    }

    private void AuditFaceAction(string action, long faceId, long? personId, long? sourcePersonId,
        string? errorType = null)
    {
        try
        {
            var coFaces = new List<long>();
            var coPersons = new List<long>();
            if (sourcePersonId is long src)
                using (var cmd = _database.Command("""
                    SELECT fa.face_id, fa.person_id
                    FROM face_person_assignments fa
                    WHERE fa.person_id = $sp AND fa.state = 'confirmed' AND fa.face_id != $f
                    LIMIT 20
                    """))
                {
                    cmd.Parameters.AddWithValue("$sp", src);
                    cmd.Parameters.AddWithValue("$f", faceId);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        coFaces.Add(reader.GetInt64(0));
                        coPersons.Add(reader.GetInt64(1));
                    }
                }
            FaceActionLogService.Record(_database, action, faceId, personId, sourcePersonId, coFaces, coPersons,
                null, SelectedFaceModelVersion ?? "unknown", errorType);
            EnsureImageDescriptionTag(faceId, personId);
        }
        catch (Exception exception)
        {
            AppLogger.Error($"记录人脸审计日志失败：{action} face={faceId}", exception);
        }
    }

    private void EnsureImageDescriptionTag(long faceId, long? personId)
    {
        if (personId is not long pid) return;
        try
        {
            using (var imageCmd = _database.Command("SELECT image_id FROM detected_faces WHERE id = $f"))
            {
                imageCmd.Parameters.AddWithValue("$f", faceId);
                var imageId = imageCmd.ExecuteScalar();
                if (imageId is null) return;
                using (var nameCmd = _database.Command("SELECT display_name FROM people WHERE id = $p"))
                {
                    nameCmd.Parameters.AddWithValue("$p", pid);
                    var name = nameCmd.ExecuteScalar() as string;
                    if (string.IsNullOrEmpty(name)) return;
                    var tag = $"人物：{name}";
                    var record = _database.GetImage((long)imageId);
                    if (record is null) return;
                    var textIndex = new Picer.Core.Search.MediaTextIndexRepository(_database);
                    textIndex.UpsertImage(record, [record.Path, record.Camera, record.Gps, tag, name], $"person-tag:{pid}");
                }
            }
        }
        catch (Exception exception)
        {
            AppLogger.Error($"更新照片人物标记失败：face={faceId}", exception);
        }
    }

    public async Task MoveFaceToUnassignedAsync(UnassignedFaceViewModel face)
        => await MoveFacesToUnassignedAsync([face]);

    public async Task MoveFacesToUnassignedAsync(IReadOnlyCollection<UnassignedFaceViewModel> faces)
    {
        var expandedFaces = ExpandOperationFaces(faces).ToArray();
        var sourceByFace = expandedFaces.GroupBy(face => face.FaceId)
            .ToDictionary(group => group.Key, group => group.Select(face => face.Record.SuggestedPersonId).FirstOrDefault());
        var faceIds = expandedFaces.Select(face => face.FaceId).Distinct().ToArray();
        if (faceIds.Length == 0) return;
        if (await TryQueueClassificationForViewAsync(new(faceIds, "unassign"),
            $"已将 {faceIds.Length} 张人脸移回待分类，可按 Ctrl+Z 撤销",
            () =>
            {
                foreach (var id in faceIds)
                    AuditFaceAction("move_to_unassigned", id, null, sourceByFace.GetValueOrDefault(id),
                        sourceByFace.GetValueOrDefault(id) is not null ? "false_positive" : "manual_unassignment");
            })) return;
        RemoveFacesFromCurrentView(faceIds);
        StatusText = $"正在后台将 {faceIds.Length} 张人脸移到待分类…";
        try
        {
            if (await TryApplyReversibleClassificationAsync(new(faceIds, "unassign")) is null)
            {
                await UiWork.RunDatabaseAsync("MoveFacesToUnassigned", () =>
                {
                    foreach (var faceId in faceIds) _peopleService.MoveFaceToUnassigned(faceId);
                });
                _services.QueueImmediateRemoteSync("人脸移回待分类");
            }
            await UiWork.RunDatabaseAsync("People.AuditUnassignedFaces", () =>
            {
                foreach (var faceId in faceIds)
                    AuditFaceAction("move_to_unassigned", faceId, null, sourceByFace.GetValueOrDefault(faceId),
                        sourceByFace.GetValueOrDefault(faceId) is not null ? "false_positive" : "manual_unassignment");
            });
            _ = RefreshPendingSummaryAsync();
            StatusText = $"已将 {faceIds.Length} 张人脸移到待分类";
        }
        catch (Exception exception)
        {
            RefreshDisplayedFaces();
            StatusText = $"移到待分类失败：{exception.Message}";
        }
    }

    public async Task IgnoreFaceAsync(UnassignedFaceViewModel face)
        => await IgnoreFacesAsync([face]);

    private readonly SemaphoreSlim _faceClassificationGate = new(1, 1);
    private readonly HashSet<long> _queuedRemovalInView = [];
    private long _faceClassificationSequence;
    private int _pendingFaceClassifications;
    private int _pendingLocalClassificationWrites;
    private readonly List<FaceClassificationUndo> _localClassificationUndo = [];

    private async Task<int?> TryApplyReversibleClassificationAsync(FaceClassificationChange change)
    {
        var operation = ++_faceClassificationSequence;
        _pendingFaceClassifications++;
        AppLogger.Info($"People classification started: operation={operation}; action={change.Action}; requested={change.FaceIds.Length}; view={DisplayedCollectionKind}; cluster={SelectedCandidateCluster?.Record.Id}; serviceMode={_services.ServiceMode}");
        await _faceClassificationGate.WaitAsync();
        try
        {
            if (_services.ServiceMode)
            {
                if (_services.SyncClient is not { UsesAccountSpace: true } sync)
                {
                    AppLogger.Info($"People classification fallback: operation={operation}; reason=no-account-sync");
                    return null;
                }
                var result = await sync.ClassifyFacesAsync(_database, change);
                AppLogger.Info($"People classification acknowledged: operation={operation}; changed={result.Changed}");
                return result.Changed;
            }
            var receipt = await UiWork.RunDatabaseAsync("People.ApplyClassification",
                () => _peopleService.ApplyClassificationChange(change));
            AppLogger.Info($"People classification saved locally: operation={operation}; changed={receipt.Changed}");
            if (receipt.Changed > 0) _localClassificationUndo.Add(receipt);
            _services.QueueImmediateRemoteSync("人脸分类");
            return receipt.Changed;
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"People classification failed: operation={operation}; errorType={exception.GetType().Name}");
            if (_services.ServiceMode) AppServices.QueueRemoteMirrorReconciliation("remote mirror sync failed");
            throw;
        }
        finally
        {
            _pendingFaceClassifications--;
            AppLogger.Info($"People classification finished: operation={operation}; pending={_pendingFaceClassifications}");
            _faceClassificationGate.Release();
        }
    }

    public async Task UndoFaceClassificationAsync()
    {
        if (_pendingLocalClassificationWrites != 0 || !await _faceClassificationGate.WaitAsync(0))
        {
            StatusText = "请等待当前人脸分类完成";
            return;
        }
        var canceledUnsent = false;
        try
        {
            if (_services.ServiceMode && _services.SyncClient is { UsesAccountSpace: true } sync)
            {
                using var connection = _database.OpenIndependentConnection();
                var epoch = connection.GetMirrorCheckpoint()?.Epoch;
                canceledUnsent = epoch is not null && connection.CancelLastUnsentFaceClassification(epoch);
                if (canceledUnsent)
                {
                    foreach (var key in _photoClassificationFeedback.Keys.Where(key =>
                        connection.GetFaceClassificationState(key) is null or "canceled").ToArray())
                        _photoClassificationFeedback.Remove(key);
                }
                else
                {
                    var token = epoch is null ? null : connection.GetLastFaceClassificationUndo(epoch);
                    if (token is null)
                    {
                        StatusText = "没有可撤销的人脸分类，待确认的操作会继续同步";
                        return;
                    }
                    await sync.UndoFaceClassificationAsync(_database, token);
                }
            }
            else if (!_services.ServiceMode && _localClassificationUndo.Count > 0)
            {
                var receipt = _localClassificationUndo[^1];
                FaceClassificationState[] restored;
                try
                {
                    restored = await UiWork.RunDatabaseAsync("People.UndoClassification",
                        () => _peopleService.UndoClassificationChange(receipt));
                }
                catch (InvalidOperationException exception) when (exception.Message is
                    "face_classification_undo_conflict" or "face_classification_missing")
                {
                    _localClassificationUndo.RemoveAt(_localClassificationUndo.Count - 1);
                    StatusText = "这条人脸分类已变化，无法撤销，请复核当前归属";
                    return;
                }
                _localClassificationUndo.RemoveAt(_localClassificationUndo.Count - 1);
                AdvanceLocalUndoRevisions(receipt.Before, restored);
                _services.QueueImmediateRemoteSync("撤销人脸分类");
            }
            else
            {
                StatusText = "当前窗口没有可撤销的人脸分类";
                return;
            }
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            StatusText = "这条人脸分类已变化，无法撤销，请复核当前归属";
            return;
        }
        catch (Exception exception)
        {
            if (_services.ServiceMode) AppServices.QueueRemoteMirrorReconciliation("remote mirror sync failed");
            StatusText = $"撤销人脸分类未完成：{exception.Message}";
            return;
        }
        finally { _faceClassificationGate.Release(); }
        await RefreshAsync();
        StatusText = canceledUnsent ? "已取消尚未发送的人脸分类" : "已撤销上一次人脸分类";
    }

    private void AdvanceLocalUndoRevisions(FaceClassificationState[] before, FaceClassificationState[] restored)
    {
        // Only resume the exact local history we just restored. An intervening
        // change from another operation must still fail the revision check.
        var restoredByFace = restored.ToDictionary(face => face.FaceId);
        var transitions = before.Where(face => (restoredByFace[face.FaceId] with { Revision = face.Revision }) == face)
            .ToDictionary(face => face.FaceId);
        for (var index = _localClassificationUndo.Count - 1; index >= 0 && transitions.Count > 0; index--)
        {
            var previous = _localClassificationUndo[index];
            for (var faceIndex = 0; faceIndex < previous.After.Length; faceIndex++)
            {
                var expected = previous.After[faceIndex];
                if (transitions.Remove(expected.FaceId, out var original) && original == expected)
                    previous.After[faceIndex] = restoredByFace[expected.FaceId];
            }
        }
    }

    public async Task IgnoreFacesAsync(IReadOnlyCollection<UnassignedFaceViewModel> faces)
    {
        var expandedFaces = ExpandOperationFaces(faces).ToArray();
        var sourceByFace = expandedFaces.GroupBy(face => face.FaceId)
            .ToDictionary(group => group.Key, group => group.Select(face => face.Record.SuggestedPersonId).FirstOrDefault());
        var faceIds = expandedFaces.Select(face => face.FaceId).Distinct().ToArray();
        if (faceIds.Length == 0) return;
        if (await TryQueueClassificationForViewAsync(new(faceIds, "ignore"),
            $"已将 {faceIds.Length} 张人脸移到不分类，可按 Ctrl+Z 撤销",
            () =>
            {
                foreach (var id in faceIds)
                    AuditFaceAction("ignore", id, null, sourceByFace.GetValueOrDefault(id),
                        sourceByFace.GetValueOrDefault(id) is not null ? "false_positive" : "unknown_person");
            })) return;
        StatusText = $"正在保存 {faceIds.Length} 张人脸的不分类标记，确认后移出列表…";
        var changed = 0;
        try
        {
            if (await TryApplyReversibleClassificationAsync(new(faceIds, "ignore")) is int reversibleChanged)
            {
                RemoveFacesFromCurrentView(faceIds);
                _ = RefreshPendingSummaryAsync();
                StatusText = reversibleChanged == 0 ? "所选人脸已在不分类"
                    : $"已将 {reversibleChanged} 张人脸移到不分类，可按 Ctrl+Z 撤销";
                await UiWork.RunDatabaseAsync("People.AuditIgnoreFaces", () =>
                {
                    foreach (var faceId in faceIds)
                        AuditFaceAction("ignore", faceId, null, sourceByFace.GetValueOrDefault(faceId),
                            sourceByFace.GetValueOrDefault(faceId) is not null ? "false_positive" : "unknown_person");
                });
                return;
            }
            changed = (await UiWork.RunDatabaseAsync("IgnoreFaces", () =>
            {
                var result = _peopleService.IgnoreFaces(faceIds);
                foreach (var faceId in faceIds)
                    AuditFaceAction("ignore", faceId, null, sourceByFace.GetValueOrDefault(faceId),
                        sourceByFace.GetValueOrDefault(faceId) is not null ? "false_positive" : "unknown_person");
                return result;
            })).Changed;
            var verified = await UiWork.ReadSnapshotAsync("People.VerifyIgnored", _database, reader => new VisionAnalysisRepository(reader).GetIgnoredFaceIds(faceIds));
            var missing = faceIds.Where(faceId => !verified.Contains(faceId)).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException($"数据库复核失败，仍有 {missing.Length} 张人脸未进入不分类");
            RemoveFacesFromCurrentView(faceIds);
            _services.QueueImmediateRemoteSync("人脸标记不分类");
            _ = RefreshPendingSummaryAsync();
            StatusText = changed == 0
                ? $"所选 {faceIds.Length} 张人脸早已是不分类；界面已重新同步"
                : $"已将 {changed} 张人脸移到不分类；人工标记已本地保存" +
                  (_services.SyncClient is not null ? "，正在同步到服务端" : "；后续自动归类会跳过");
        }
        catch (Exception exception)
        {
            AppLogger.Error($"移动人脸到不分类失败：{string.Join(',', faceIds)}", exception);
            if (_services.ServiceMode && _services.SyncClient is { UsesAccountSpace: true })
            {
                RefreshDisplayedFaces();
                StatusText = $"未获服务端确认，正在复核索引：{exception.Message}";
                return;
            }
            var alreadyIgnored = await UiWork.ReadSnapshotAsync("People.VerifyIgnored", _database, reader => new VisionAnalysisRepository(reader).GetIgnoredFaceIds(faceIds));
            if (faceIds.All(alreadyIgnored.Contains))
            {
                _services.QueueImmediateRemoteSync("人脸标记不分类状态复核");
                _ = RefreshPendingSummaryAsync();
                foreach (var item in DisplayedFaces.Where(item => faceIds.Contains(item.FaceId)).ToArray())
                    DisplayedFaces.Remove(item);
                RemoveFacesFromCurrentView(faceIds);
                StatusText = $"所选 {faceIds.Length} 张人脸已是不分类；界面已重新同步";
            }
            else
            {
                RefreshDisplayedFaces();
                StatusText = $"移动到不分类失败：{exception.Message}";
            }
        }
    }

    public Task IgnoreCandidateClusterAsync(CandidateClusterViewModel cluster)
        => IgnoreFacesAsync(cluster.Faces.Select(CreateFaceItem).ToArray());

    private async Task<bool> TryQueueClassificationForViewAsync(FaceClassificationChange change, string savedMessage,
        Action? audit = null)
    {
        if (!_services.ServiceMode || _services.SyncClient is not { UsesAccountSpace: true } sync) return false;
        var count = change.FaceIds.Length;
        var operationId = Guid.NewGuid();
        var key = operationId.ToString("N");
        var feedback = new TaskCompletionSource<PhotoClassificationFeedback?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _photoClassificationFeedback.Add(key, feedback);
        StatusText = $"正在记录 {count} 张人脸的分类操作…";
        _pendingLocalClassificationWrites++;
        try { await sync.QueueFaceClassificationAsync(_database, change, operationId: operationId); }
        catch (Exception exception)
        {
            _photoClassificationFeedback.Remove(key);
            feedback.TrySetResult(null);
            AppLogger.Warn($"People classification queue write failed; errorType={exception.GetType().Name}");
            StatusText = "人脸分类未能写入本机队列，请重试";
            return true;
        }
        finally { _pendingLocalClassificationWrites--; }
        if (change.Action == "create_person" && NewPersonName.Trim() == change.NewPersonName)
            NewPersonName = "";
        var revision = ++_faceClassificationSequence;
        _queuedRemovalInView.UnionWith(change.FaceIds);
        RemoveFacesFromCurrentView(change.FaceIds);
        StatusText = $"已保存 {count} 张人脸的操作，后台正在同步";
        feedback.TrySetResult(new(revision, savedMessage, audit));
        _ = PublishQueuedClassificationAsync(sync);
        AppLogger.Info($"People classification queued locally: action={change.Action}; requested={count}");
        return true;
    }

    private Task<HashSet<long>> ReadQueuedFaceRemovalsAsync(CancellationToken cancellationToken) =>
        _services.ServiceMode && _services.SyncClient is { UsesAccountSpace: true }
            ? Task.Run(() =>
            {
                using var reader = _database.OpenIndependentConnection();
                return reader.GetQueuedFaceRemovalIds();
            }, cancellationToken)
            : Task.FromResult(new HashSet<long>());

    private async Task PublishQueuedClassificationAsync(IndexSyncClient sync)
    {
        try
        {
            await Task.Run(() => sync.ResumeFaceClassificationAsync(_database));
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"People queued classification deferred; errorType={exception.GetType().Name}");
            AppServices.QueueRemoteMirrorReconciliation("remote mirror sync failed");
        }
    }

    private void OnPhotoClassificationSettled(object? sender, PhotoClassificationSettlement settlement)
    {
        _ = _peopleDispatcher.BeginInvoke(new Action(async () =>
        {
            if (_disposed) return;
            var feedback = _photoClassificationFeedback.Remove(settlement.OperationId, out var entry) ? await entry.Task : null;
            if (_disposed) return;
            if (!settlement.NeedsReview && feedback?.Audit is { } audit)
            {
                try { await UiWork.RunDatabaseAsync("People.AuditQueuedClassification", audit); }
                catch (Exception exception) { AppLogger.Warn($"People classification audit deferred; errorType={exception.GetType().Name}"); }
            }
            if (_disposed || !_isLoaded && feedback is null) return;
            var revision = _faceClassificationSequence;
            try { await RefreshAsync(); }
            catch (OperationCanceledException) { return; }
            catch (Exception exception)
            {
                AppLogger.Warn($"People queued classification view refresh deferred; errorType={exception.GetType().Name}");
                return;
            }
            if (_disposed || revision != _faceClassificationSequence || feedback is not null && feedback.Revision != revision) return;
            StatusText = settlement.NeedsReview ? "人脸分类需要复核，请查看重新刷新的列表"
                : settlement.Changed == 0 ? "所选人脸已是该分类"
                : feedback?.SavedMessage ?? "后台人脸分类已同步";
        }));
    }

    [RelayCommand]
    private Task ShowUnassignedFacesAsync() => ShowUnassignedFacesCoreAsync(collapseBursts: true);

    private async Task ShowUnassignedFacesCoreAsync(bool collapseBursts, GatewayPeopleBrowseSnapshot? refreshSnapshot = null)
    {
        var stopwatch = Stopwatch.StartNew();
        AppLogger.Info("People pending-faces load started");
        _collectionLoadCancellation?.Cancel();
        SelectedPerson = null;
        SelectedCandidateCluster = null;
        DisplayedCollectionKind = DisplayedFaceCollectionKind.Unassigned;
        if (refreshSnapshot is null)
        {
            DisplayedFaces.Clear();
            DisplayedFacesTitle = "待分类人脸 · 正在加载…";
        }
        var cancellation = _collectionLoadCancellation = new CancellationTokenSource();
        var modelVersion = SelectedFaceModelVersion;
        try
        {
            var queuedRemovals = await ReadQueuedFaceRemovalsAsync(cancellation.Token);
            var snapshot = refreshSnapshot ?? (_services.ServiceMode
                ? await _services.Gateway.GetPeopleBrowseSnapshotAsync("pending", modelVersion, limit: 5000, cancellationToken: cancellation.Token)
                : await UiWork.ReadSnapshotAsync("People.Pending", _database, connection =>
                {
                    var reader = new VisionAnalysisRepository(connection);
                    return new GatewayPeopleBrowseSnapshot(new PeopleService(connection).GetAll(),
                        reader.GetUnassignedFaces(5000, modelVersion), reader.GetCandidateClusters(modelVersion),
                        reader.GetSuggestedPersonGroups(modelVersion), reader.GetFaceWorkQueueCounts(modelVersion),
                        reader.GetFacePartitionCounts(modelVersion ?? "insightface-arcface"), reader.GetIgnoredFaceCount(), reader.GetSummary(),
                        reader.GetFaceTrainingHistory(modelVersion ?? "insightface-arcface"));
                }, cancellation.Token));
            queuedRemovals.UnionWith(await ReadQueuedFaceRemovalsAsync(cancellation.Token));
            IReadOnlyList<UnassignedFaceRecord> records = queuedRemovals.Count == 0 ? snapshot.Faces
                : snapshot.Faces.Where(face => !queuedRemovals.Contains(face.FaceId)).ToArray();
            cancellation.Token.ThrowIfCancellationRequested();
            if (DisplayedCollectionKind != DisplayedFaceCollectionKind.Unassigned) return;
            // A model switch should paint the pending faces immediately. The
            // burst grouping query is useful for the settled view, but it is
            // not allowed to delay the first render of a newly selected model.
            var items = collapseBursts && !_services.ServiceMode
                ? await BuildBurstAwareFaceItemsAsync(records, cancellation.Token)
                : records.Select(CreateFaceItem).ToArray();
            if (DisplayedCollectionKind != DisplayedFaceCollectionKind.Unassigned) return;
            if (refreshSnapshot is not null && DisplayedFaces.Count > 0 && _services.ServiceMode)
            {
                UpdateDisplayedFaces(items);
                UnassignedFaces.Clear();
                foreach (var item in DisplayedFaces) UnassignedFaces.Add(item);
            }
            else
            {
                if (refreshSnapshot is not null) DisplayedFaces.Clear();
                UnassignedFaces.Clear();
                await UiWork.AddInBatchesAsync(items, item =>
                {
                    if (_queuedRemovalInView.Contains(item.FaceId)) return;
                    UnassignedFaces.Add(item); DisplayedFaces.Add(item);
                    QueueDisplayedFaceThumbnail(item, cancellation.Token);
                }, cancellation.Token, batchSize: 30);
            }
            UnassignedSummary = $"待处理人脸 · {snapshot.WorkQueue.Total}（待确认 {snapshot.WorkQueue.Suggested} / 待命名 {snapshot.WorkQueue.Candidate} / 待分类 {snapshot.WorkQueue.Unassigned}）";
            _ = RefreshClassificationHistoryAsync(cancellation.Token);
            var standaloneTotal = snapshot.WorkQueue.Suggested + snapshot.WorkQueue.Unassigned;
            DisplayedFacesTitle = records.Count < standaloneTotal
                ? $"待处理人脸（已显示 {records.Count} / 共 {standaloneTotal}）"
                : $"待处理人脸（{standaloneTotal}）";
            AppLogger.Info($"People pending-faces load completed; records={records.Count}; rendered={DisplayedFaces.Count}; elapsedMs={stopwatch.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException) { AppLogger.Info($"People pending-faces load canceled; elapsedMs={stopwatch.ElapsedMilliseconds}"); }
        catch (Exception exception)
        {
            AppLogger.Error("People pending-faces load failed", exception);
            if (!cancellation.IsCancellationRequested)
            {
                DisplayedFacesTitle = "待分类人脸 · 加载失败";
                StatusText = "人脸加载失败，请刷新；详细信息已写入日志";
            }
        }
    }

    [RelayCommand]
    private async Task ShowIgnoredFacesAsync()
    {
        var preserveDisplayed = DisplayedCollectionKind == DisplayedFaceCollectionKind.Ignored;
        _collectionLoadCancellation?.Cancel();
        _collectionLoadCancellation?.Dispose();
        SelectedPerson = null;
        SelectedCandidateCluster = null;
        DisplayedCollectionKind = DisplayedFaceCollectionKind.Ignored;
        if (!preserveDisplayed)
        {
            DisplayedFaces.Clear();
            DisplayedFacesTitle = "不分类 · 正在加载…";
            StatusText = "正在加载不分类人脸…";
        }
        var cancellation = _collectionLoadCancellation = new CancellationTokenSource();
        try
        {
            var queuedRemovals = await ReadQueuedFaceRemovalsAsync(cancellation.Token);
            var records = _services.ServiceMode
                ? (await _services.Gateway.GetPeopleBrowseSnapshotAsync("ignored", SelectedFaceModelVersion,
                    limit: 5000, cancellationToken: cancellation.Token)).Faces
                : await LoadOrderedFacesAsync(reader => reader.GetIgnoredFaces(5000, SelectedFaceModelVersion), cancellation.Token);
            queuedRemovals.UnionWith(await ReadQueuedFaceRemovalsAsync(cancellation.Token));
            if (queuedRemovals.Count > 0)
                records = records.Where(face => !queuedRemovals.Contains(face.FaceId)).ToArray();
            cancellation.Token.ThrowIfCancellationRequested();
            if (DisplayedCollectionKind != DisplayedFaceCollectionKind.Ignored) return;
            var items = _services.ServiceMode ? records.Select(CreateFaceItem).ToArray()
                : await BuildBurstAwareFaceItemsAsync(records, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (DisplayedCollectionKind != DisplayedFaceCollectionKind.Ignored) return;
            if (preserveDisplayed)
            {
                UpdateDisplayedFaces(items.Where(item => !_queuedRemovalInView.Contains(item.FaceId)).ToArray());
            }
            else
            {
                await UiWork.AddInBatchesAsync(items, item =>
                {
                    if (_queuedRemovalInView.Contains(item.FaceId)) return;
                    DisplayedFaces.Add(item);
                    QueueDisplayedFaceThumbnail(item, cancellation.Token);
                    DisplayedFacesTitle = $"不分类 · {DisplayedFaces.Count}/{items.Count} 项";
                }, cancellation.Token, batchSize: 30);
            }
            DisplayedFacesTitle = $"不分类（{records.Count}）";
            StatusText = records.Count == 0 ? "当前没有标记为不分类的人脸" : $"已显示 {records.Count} 张不分类人脸";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            AppLogger.Error("People ignored-faces load failed", exception);
            if (!cancellation.IsCancellationRequested)
            {
                if (!preserveDisplayed) DisplayedFacesTitle = "不分类 · 加载失败";
                StatusText = "人脸加载失败，请刷新；详细信息已写入日志";
            }
        }
    }

    private async Task<UnassignedFaceRecord[]> LoadOrderedFacesAsync(
        Func<VisionAnalysisRepository, IReadOnlyList<UnassignedFaceRecord>> read, CancellationToken cancellationToken)
    {
        if (_services.ServiceMode) return read(new VisionAnalysisRepository(_database)).ToArray();
        var snapshot = await UiWork.ReadSnapshotAsync("People.FaceOrder.Read", _database, connection =>
        {
            var reader = new VisionAnalysisRepository(connection);
            var faces = read(reader);
            return (Faces: faces, Embeddings: reader.GetFaceEmbeddings(faces.Select(face => face.FaceId)));
        }, cancellationToken);
        // CPU-heavy feature ordering must not hold the shared database gate:
        // video scan and model history reads need to remain responsive.
        return await Task.Run(() => FaceFeatureOrderer.Order(snapshot.Faces, snapshot.Embeddings).ToArray(), cancellationToken);
    }

    [RelayCommand]
    private async Task BuildCandidateClustersAsync()
    {
        try
        {
        StatusText = "正在分析陌生人物候选组…";
        var result = _services.ServiceMode
            ? (await OrganizeRemoteFacesAsync("cluster")).Clusters
            : await UiWork.RunDatabaseAsync(() => _unknownFaceClusterer.Rebuild(modelVersion: SelectedFaceModelVersion));
        if (!_services.ServiceMode) _services.QueueImmediateRemoteSync("人物候选分组更新");
        _ = RefreshPendingSummaryAsync();
        await RefreshAsync();
        StatusText = $"候选分组完成：{result.ClusterCount} 组、{result.ClusteredFaces} 张脸，未成组 {result.Considered - result.ClusteredFaces} 张";
        }
        catch (Exception ex) { StatusText = $"候选分组未完成：{ex.Message}"; }
    }

    private async Task<FaceOrganizationResult> OrganizeRemoteFacesAsync(string mode, CancellationToken cancellationToken = default)
    {
        var client = _services.SyncClient ?? throw new InvalidOperationException("照片空间连接尚未就绪。");
        var result = await client.OrganizeFacesAsync(_database, SelectedFaceModelVersion ?? "insightface-arcface", mode, cancellationToken);
        await _services.SyncRemoteMirrorAsync(cancellationToken, requireMetadataSync: true);
        return result;
    }

    [RelayCommand]
    private async Task NameCandidateClusterAsync()
    {
        if (string.IsNullOrWhiteSpace(NewPersonName))
        {
            StatusText = "请输入人物名称";
            return;
        }
        if (SelectedCandidateCluster is null)
        {
            await CreatePersonAsync();
            return;
        }
        var name = NewPersonName;
        var faces = SelectedCandidateCluster.Faces.Select(CreateFaceItem).ToArray();
        await CreatePersonWithFacesAsync(name, faces);
    }

    [RelayCommand]
    private async Task AssignCandidateClusterToSelectedPersonAsync()
    {
        if (SelectedCandidateCluster is null || CandidateTargetPerson is null)
        {
            StatusText = "请先选择一个待命名人物组和目标已命名人物";
            return;
        }
        var person = CandidateTargetPerson;
        var faceIds = SelectedCandidateCluster.Faces.Select(face => face.FaceId).Distinct().ToArray();
        if (faceIds.Length == 0) return;
        if (await TryQueueClassificationForViewAsync(new(faceIds, "move", person.Id),
            $"已将 {faceIds.Length} 张人脸归入「{person.DisplayName}」，可按 Ctrl+Z 撤销")) return;
        try
        {
            if (await TryApplyReversibleClassificationAsync(new(faceIds, "move", person.Id)) is null)
            {
                await UiWork.RunDatabaseAsync(() => _peopleService.MoveFaces(faceIds, person.Id));
                await PublishConfirmedFacesAsync(faceIds);
            }
            RemoveFacesFromCurrentView(faceIds);
            _ = RefreshPendingSummaryAsync();
            StatusText = $"已将候选组中的 {faceIds.Length} 张人脸归入“{person.DisplayName}”";
        }
        catch (Exception exception)
        {
            StatusText = $"未完成候选组归类：{exception.Message}";
        }
    }

    partial void OnSelectedCandidateClusterChanged(CandidateClusterViewModel? value)
    {
        if (_suppressCollectionSelectionCallbacks || value is null) return;
        _collectionLoadCancellation?.Cancel();
        _personLoadCancellation?.Cancel();
        _clusterLoadCancellation?.Cancel();
        SelectedClusterFaces.Clear();
        var cancellation = _clusterLoadCancellation = new CancellationTokenSource();
        SetOtherCollectionSelectionsToNull(clearPerson: true, clearCandidate: false, clearSuggested: true);
        DisplayedCollectionKind = DisplayedFaceCollectionKind.CandidateCluster;
        DisplayedFaces.Clear();
        DisplayedFacesTitle = $"{value.Summary} · 正在加载…";
        _ = LoadCandidateClusterAsync(value, cancellation.Token);
    }

    partial void OnSelectedSuggestedPersonGroupChanged(SuggestedPersonGroupViewModel? value)
    {
        if (_suppressCollectionSelectionCallbacks || value is null) return;
        _collectionLoadCancellation?.Cancel();
        _personLoadCancellation?.Cancel();
        _clusterLoadCancellation?.Cancel();
        DisplayedFaces.Clear();
        SetOtherCollectionSelectionsToNull(clearPerson: true, clearCandidate: true, clearSuggested: false);
        DisplayedCollectionKind = DisplayedFaceCollectionKind.SuggestedGroup;
        DisplayedFacesTitle = $"{value.GroupTitle} · 正在加载…";
        var cancellation = _collectionLoadCancellation = new CancellationTokenSource();
        LoadSuggestedPersonGroupAsync(value, cancellation.Token).Forget();
    }

    private async Task LoadSuggestedPersonGroupAsync(SuggestedPersonGroupViewModel group, CancellationToken cancellationToken)
    {
        try
        {
            var faces = await LoadOrderedFacesAsync(_ => group.Faces, cancellationToken);
            var items = group.Record.IsAssignmentConflict ? faces.Select(CreateFaceItem).ToArray()
                : await BuildBurstAwareFaceItemsAsync(faces, cancellationToken);
            await UiWork.AddInBatchesAsync(items, item =>
            {
                if (_queuedRemovalInView.Contains(item.FaceId) || !group.Faces.Any(face => face.FaceId == item.FaceId)) return;
                DisplayedFaces.Add(item);
                QueueDisplayedFaceThumbnail(item, cancellationToken);
                DisplayedFacesTitle = $"{group.GroupTitle} · {DisplayedFaces.Count}/{items.Count}";
            }, cancellationToken, batchSize: 30);
            DisplayedFacesTitle = $"{group.GroupTitle}（{DisplayedFaces.Count}）";
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private async Task ConfirmSuggestedPersonGroupAsync()
    {
        if (SelectedSuggestedPersonGroup is not { } group) { StatusText = "请先选择一个待确认推荐组"; return; }
        if (group.Record.IsAssignmentConflict) { StatusText = "请在每张冲突人脸上选择要保留的标注"; return; }
        var faceIds = group.Faces.Select(face => face.FaceId).Distinct().ToArray();
        if (faceIds.Length == 0) return;
        if (await TryQueueClassificationForViewAsync(new(faceIds, "move", group.Record.PersonId),
            $"已整组确认为「{group.Record.PersonName}」，可按 Ctrl+Z 撤销")) return;
        StatusText = $"正在确认推荐组“{group.Record.PersonName}”的 {faceIds.Length} 张人脸…";
        try
        {
            if (await TryApplyReversibleClassificationAsync(new(faceIds, "move", group.Record.PersonId)) is null)
            {
                await UiWork.RunDatabaseAsync("People.ConfirmSuggestedGroup",
                    () => _peopleService.MoveFaces(faceIds, group.Record.PersonId));
                await PublishConfirmedFacesAsync(faceIds);
            }
        }
        catch (Exception exception)
        {
            StatusText = $"整组确认失败：{exception.Message}";
            return;
        }
        RemoveFacesFromCurrentView(faceIds);
        _ = RefreshPendingSummaryAsync();
        StatusText = $"已整组确认为“{group.Record.PersonName}”：{faceIds.Length} 张人脸";
    }

    private async Task LoadCandidateClusterAsync(CandidateClusterViewModel cluster, CancellationToken cancellationToken)
    {
        try
        {
            var faces = await LoadOrderedFacesAsync(_ => cluster.Faces, cancellationToken);
            var items = await BuildBurstAwareFaceItemsAsync(faces, cancellationToken);
            await UiWork.AddInBatchesAsync(items, item =>
            {
                if (!cluster.Faces.Any(face => face.FaceId == item.FaceId)) return;
                SelectedClusterFaces.Add(item);
                DisplayedFaces.Add(item);
                QueueDisplayedFaceThumbnail(item, cancellationToken);
                DisplayedFacesTitle = $"候选人物 · {DisplayedFaces.Count} / {items.Count} 项";
            }, cancellationToken);
            DisplayedFacesTitle = $"{cluster.Summary}（可输入名称后确认整组）";
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private async Task RemoveSelectedFaceFromClusterAsync()
    {
        if (SelectedCandidateCluster is null || SelectedClusterFace is null)
        { StatusText = "请先选择候选组中的一张错误人脸"; return; }
        var clusterId = SelectedCandidateCluster.Record.Id;
        var faceId = SelectedClusterFace.FaceId;
        try
        {
        if (_services.ServiceMode)
        {
            var client = _services.SyncClient ?? throw new InvalidOperationException("照片空间连接尚未就绪。");
            await client.RemoveFaceCandidateAsync(_database, clusterId, faceId);
            await _services.SyncRemoteMirrorAsync(requireMetadataSync: true);
        }
        else
        {
            await UiWork.RunDatabaseAsync(() => _repository.RemoveFaceFromCandidateCluster(clusterId, faceId));
            _services.QueueImmediateRemoteSync("拆出候选人脸");
            _ = RefreshPendingSummaryAsync();
        }
        StatusText = "已从候选组拆出该人脸；人脸仍保留在未归类列表中";
        await RefreshAsync();
        }
        catch (Exception ex) { StatusText = $"拆出候选人脸未完成：{ex.Message}"; }
    }

    public void Dispose()
    {
        _disposed = true;
        _photoClassificationFeedback.Clear();
        _analysisCancellation?.Cancel();
        _analysisCancellation?.Dispose();
        _organizeGate.Dispose();
        _pageLoadCancellation?.Cancel();
        _pageLoadCancellation?.Dispose();
        _personLoadCancellation?.Cancel();
        _personLoadCancellation?.Dispose();
        _clusterLoadCancellation?.Cancel();
        _clusterLoadCancellation?.Dispose();
        _collectionLoadCancellation?.Cancel();
        _collectionLoadCancellation?.Dispose();
        DisplayedFaces.CollectionChanged -= OnDisplayedFacesChanged;
        _displayedThumbnailCancellation.Cancel();
        _displayedThumbnailCancellation.Dispose();
    }

    public async Task LoadClusterThumbnailAsync(CandidateClusterViewModel item, CancellationToken cancellationToken)
    {
        if (item.RepresentativeThumbnailSource is not null) return;
        var representative = item.Faces.FirstOrDefault();
        if (representative is null) return;
        var image = await GetFaceThumbnailAsync(representative, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (CandidateClusters.Contains(item)) item.SetRepresentativeThumbnail(image.Path, image.Bitmap);
    }

    private async Task LoadClusterMemberThumbnailAsync(UnassignedFaceViewModel item)
    {
        var image = await GetFaceThumbnailAsync(item.Record);
        if (SelectedClusterFaces.Contains(item)) item.SetThumbnail(image.Path, image.Bitmap);
    }

    partial void OnSelectedPersonChanged(PersonSummary? value)
    {
        if (_suppressPersonSelectionLoad || _suppressCollectionSelectionCallbacks || value is null) return;
        _collectionLoadCancellation?.Cancel();
        _clusterLoadCancellation?.Cancel();
        _personLoadCancellation?.Cancel();
        _personLoadCancellation?.Dispose();
        AssignedFaces.Clear();
        PersonVideoFaces.Clear();
        var cancellation = _personLoadCancellation = new CancellationTokenSource();
        SetOtherCollectionSelectionsToNull(clearPerson: false, clearCandidate: true, clearSuggested: true);
        DisplayedCollectionKind = DisplayedFaceCollectionKind.NamedPerson;
        DisplayedFacesTitle = $"{value.DisplayName} · {CurrentClassificationModelLabel()} · 正在加载…";
        DisplayedFaces.Clear();
        AppLogger.Info($"People named-person selection: person={value.Id}");
        _ = LoadPersonFacesAsync(value, cancellation.Token);
    }

    private void SetOtherCollectionSelectionsToNull(bool clearPerson, bool clearCandidate, bool clearSuggested)
    {
        _suppressCollectionSelectionCallbacks = true;
        try
        {
            if (clearPerson) SelectedPerson = null;
            if (clearCandidate) SelectedCandidateCluster = null;
            if (clearSuggested) SelectedSuggestedPersonGroup = null;
        }
        finally
        {
            _suppressCollectionSelectionCallbacks = false;
        }
    }

    private async Task LoadPersonFacesAsync(PersonSummary person, CancellationToken cancellationToken, bool preserveDisplayed = false)
    {
        var loadStarted = Stopwatch.StartNew();
        AppLogger.Info($"People named-person load started: personId={person.Id}");
        try
        {
            var queuedRemovals = await ReadQueuedFaceRemovalsAsync(cancellationToken);
            var remoteSnapshot = _services.ServiceMode
                ? await _services.Gateway.GetPeopleBrowseSnapshotAsync("person", personId: person.Id,
                    limit: 5000, cancellationToken: cancellationToken)
                : null;
            var photos = _services.ServiceMode
                ? remoteSnapshot!.Faces.ToArray()
                : await UiWork.ReadSnapshotAsync("People.NamedFaces.Load", _database, connection =>
                    new VisionAnalysisRepository(connection).GetPersonFaces(person.Id).ToArray(), cancellationToken);
            queuedRemovals.UnionWith(await ReadQueuedFaceRemovalsAsync(cancellationToken));
            if (queuedRemovals.Count > 0)
                photos = photos.Where(face => !queuedRemovals.Contains(face.FaceId)).ToArray();
            VideoFaceTimelineRecord[] localVideos = _services.ServiceMode ? []
                : await UiWork.ReadSnapshotAsync("People.NamedVideoFaces.Load", _database, connection =>
                    _services.VideoFaceTimeline?.WithDatabase(connection).GetPersonFaces(person.Id).ToArray() ?? [], cancellationToken);
            var remoteVideos = remoteSnapshot?.VideoFacesOrEmpty ?? [];
            AppLogger.Info($"People named-person records ready: personId={person.Id}; photos={photos.Length}; videos={(_services.ServiceMode ? remoteVideos.Count : localVideos.Length)}; elapsedMs={loadStarted.ElapsedMilliseconds}");
            var faces = await LoadOrderedFacesAsync(_ => photos, cancellationToken);
            if (cancellationToken.IsCancellationRequested || SelectedPerson?.Id != person.Id) return;
            var items = await BuildBurstAwareFaceItemsAsync(faces, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (preserveDisplayed && _services.ServiceMode)
            {
                UpdateDisplayedFaces(items.Where(item => !_queuedRemovalInView.Contains(item.FaceId)).ToArray());
                AssignedFaces.Clear();
                foreach (var item in DisplayedFaces) AssignedFaces.Add(item);
            }
            else
            {
                if (preserveDisplayed) { AssignedFaces.Clear(); DisplayedFaces.Clear(); }
                await UiWork.AddInBatchesAsync(items, item =>
                {
                    if (_queuedRemovalInView.Contains(item.FaceId)) return;
                    AssignedFaces.Add(item);
                    DisplayedFaces.Add(item);
                    QueueDisplayedFaceThumbnail(item, cancellationToken);
                DisplayedFacesTitle = $"{person.DisplayName} · {AssignedFaces.Count} / {items.Count} 项";
                }, cancellationToken);
            }
            DisplayedFacesTitle = $"{person.DisplayName} · {AssignedFaces.Count} 张人脸 · {CurrentClassificationModelLabel()}";
            PersonVideoFaces.Clear();
            if (_services.ServiceMode)
            {
                foreach (var record in remoteVideos)
                {
                    var item = new VideoFaceItemViewModel(record.Face, _services, remoteVideo: record.Video,
                        remoteKeyframe: record.Keyframe, remoteKeyframeOrdinal: record.KeyframeOrdinal);
                    PersonVideoFaces.Add(item);
                    _ = item.LoadThumbnailAsync(cancellationToken);
                }
            }
            else
            {
                foreach (var record in localVideos)
                {
                    var item = new VideoFaceItemViewModel(record, _services);
                    PersonVideoFaces.Add(item);
                    _ = item.LoadThumbnailAsync(cancellationToken);
                }
            }
            if (PersonVideoFaces.Count > 0) DisplayedFacesTitle += $" + {PersonVideoFaces.Count} 张视频人脸";
            AppLogger.Info($"People named-person loaded: person={person.Id}; photos={AssignedFaces.Count}; videos={PersonVideoFaces.Count}; elapsedMs={loadStarted.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            AppLogger.Error($"People named-person load failed: person={person.Id}", exception);
            if (SelectedPerson?.Id == person.Id)
            {
                DisplayedFacesTitle = $"{person.DisplayName} · 加载失败";
                StatusText = $"加载人物“{person.DisplayName}”失败，详细信息已写入日志";
            }
        }
    }

    private async Task LoadAssignedFaceThumbnailAsync(UnassignedFaceViewModel item)
    {
        var image = await GetFaceThumbnailAsync(item.Record);
        if (AssignedFaces.Contains(item)) item.SetThumbnail(image.Path, image.Bitmap);
    }

    private UnassignedFaceViewModel CreateFaceItem(UnassignedFaceRecord record) =>
        new(record, _services.ServiceMode ? null : _faceThumbnails.GetCachedPath(record.FaceId) ?? GetSafePreviewPath(record));

    private async Task<IReadOnlyList<UnassignedFaceViewModel>> BuildBurstAwareFaceItemsAsync(
        IReadOnlyList<UnassignedFaceRecord> records, CancellationToken cancellationToken)
    {
        if (records.Count == 0) return [];
        if (_services.ServiceMode) return records.Select(CreateFaceItem).ToArray();
        var groups = await UiWork.ReadSnapshotAsync("People.BurstGroups.Load", _database, connection =>
            new BurstGroupService(connection).GetGroupsForImages(records.Select(face => face.ImageId)), cancellationToken);
        var groupByImage = groups.Values.SelectMany(group => group.ImageIds.Select(imageId => (imageId, group)))
            .ToDictionary(value => value.imageId, value => value.group);
        var recordsByImage = records.GroupBy(face => face.ImageId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var handled = new HashSet<long>();
        var result = new List<UnassignedFaceViewModel>(records.Count);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!groupByImage.TryGetValue(record.ImageId, out var group))
            {
                result.Add(CreateFaceItem(record));
                continue;
            }
            if (!handled.Add(group.Id)) continue;
            var members = group.ImageIds
                .Where(recordsByImage.ContainsKey)
                .SelectMany(imageId => recordsByImage[imageId])
                .Select(CreateFaceItem).ToArray();
            if (members.Select(face => face.Record.ImageId).Distinct().Count() < 2)
            {
                result.AddRange(members);
                continue;
            }
            members[0].ConfigureBurst(members, ToggleFaceBurst);
            result.Add(members[0]);
        }
        return result;
    }

    private void ToggleFaceBurst(UnassignedFaceViewModel representative)
    {
        var index = DisplayedFaces.IndexOf(representative);
        if (index < 0) return;
        if (representative.IsBurstExpanded)
        {
            foreach (var member in representative.BurstOperationFaces.Skip(1)) DisplayedFaces.Remove(member);
            representative.IsBurstExpanded = false;
            return;
        }
        representative.IsBurstExpanded = true;
        foreach (var member in representative.BurstOperationFaces.Skip(1).Reverse())
        {
            DisplayedFaces.Insert(index + 1, member);
            QueueDisplayedFaceThumbnail(member);
        }
    }

    private static UnassignedFaceViewModel[] ExpandOperationFaces(IEnumerable<UnassignedFaceViewModel> faces) =>
        faces.SelectMany(face => face.BurstOperationFaces).DistinctBy(face => face.FaceId).ToArray();

    private static string? GetSafePreviewPath(UnassignedFaceRecord record) =>
        !string.IsNullOrWhiteSpace(record.ThumbnailPath) && File.Exists(record.ThumbnailPath)
            ? record.ThumbnailPath
            : null;

    private void RefreshDisplayedFaces()
    {
        RefreshAsync().Forget();
    }

    private void RemoveFacesFromCurrentView(IReadOnlyCollection<long> faceIds)
    {
        // Update the action button immediately. The authoritative counts are
        // refreshed asynchronously after the database mutation completes.
        if (DisplayedCollectionKind is DisplayedFaceCollectionKind.Unassigned
            or DisplayedFaceCollectionKind.CandidateCluster
            or DisplayedFaceCollectionKind.SuggestedGroup)
        {
            UnassignedSummary = "待处理人脸 · 正在同步…";
            Interlocked.Increment(ref _pendingSummaryGeneration);
        }
        var ids = faceIds.ToHashSet();
        foreach (var stack in DisplayedFaces.Where(item => item.IsBurstStack
                     && item.BurstOperationFaces.Any(member => ids.Contains(member.FaceId))).ToArray())
        {
            var remaining = stack.BurstOperationFaces.Where(member => !ids.Contains(member.FaceId)).ToArray();
            if (remaining.Length == 0) continue;
            var index = DisplayedFaces.IndexOf(stack);
            foreach (var member in stack.BurstOperationFaces.Skip(1)) DisplayedFaces.Remove(member);
            stack.IsBurstExpanded = false;
            if (remaining.Select(member => member.Record.ImageId).Distinct().Count() > 1)
            {
                remaining[0].ConfigureBurst(remaining, ToggleFaceBurst);
                DisplayedFaces[index] = remaining[0];
                QueueDisplayedFaceThumbnail(remaining[0]);
            }
            else
            {
                DisplayedFaces.RemoveAt(index);
                foreach (var item in remaining.Reverse())
                {
                    item.ConfigureBurst([item], ToggleFaceBurst);
                    DisplayedFaces.Insert(index, item);
                    QueueDisplayedFaceThumbnail(item);
                }
            }
        }
        foreach (var item in DisplayedFaces.Where(item => ids.Contains(item.FaceId)).ToArray()) DisplayedFaces.Remove(item);
        foreach (var item in AssignedFaces.Where(item => ids.Contains(item.FaceId)).ToArray()) AssignedFaces.Remove(item);
        foreach (var item in SelectedClusterFaces.Where(item => ids.Contains(item.FaceId)).ToArray()) SelectedClusterFaces.Remove(item);
        foreach (var item in UnassignedFaces.Where(item => ids.Contains(item.FaceId)).ToArray()) UnassignedFaces.Remove(item);
        foreach (var cluster in CandidateClusters.ToArray())
        {
            cluster.RemoveFaces(ids);
            if (cluster.FaceCount >= 2 || ReferenceEquals(SelectedCandidateCluster, cluster)) continue;
            CandidateClusters.Remove(cluster);
        }
        foreach (var group in SuggestedPersonGroups.ToArray())
        {
            group.RemoveFaces(ids);
            if (group.Record.IsAssignmentConflict || group.FaceCount > 0 || ReferenceEquals(SelectedSuggestedPersonGroup, group)) continue;
            SuggestedPersonGroups.Remove(group);
        }
        if (SelectedDisplayedFace is not null && ids.Contains(SelectedDisplayedFace.FaceId)) SelectedDisplayedFace = null;
        DisplayedFacesTitle = DisplayedCollectionKind switch
        {
            DisplayedFaceCollectionKind.NamedPerson => $"{SelectedPerson?.DisplayName ?? "人物"} · {DisplayedFaces.Count} 张人脸 · {CurrentClassificationModelLabel()}",
            DisplayedFaceCollectionKind.CandidateCluster => $"候选人物 · {DisplayedFaces.Count} 张人脸",
            DisplayedFaceCollectionKind.SuggestedGroup => SelectedSuggestedPersonGroup is { } group
                ? $"{group.GroupTitle}（{DisplayedFaces.Count}）"
                : "待确认推荐组已处理完毕",
            DisplayedFaceCollectionKind.Unassigned => $"待分类人脸（{DisplayedFaces.Count}）",
            DisplayedFaceCollectionKind.Ignored => $"不分类（{DisplayedFaces.Count}）",
            _ => DisplayedFacesTitle
        };
    }

    private long _pendingSummaryGeneration;

    private async Task RefreshPendingSummaryAsync()
    {
        var modelVersion = SelectedFaceModelVersion;
        try
        {
            var generation = Interlocked.Increment(ref _pendingSummaryGeneration);
            var counts = _services.ServiceMode
                ? (await _services.Gateway.GetPeopleBrowseSnapshotAsync("summary", modelVersion, limit: 1)).WorkQueue
                : await UiWork.ReadSnapshotAsync("People.PendingSummary", _database,
                    reader => new VisionAnalysisRepository(reader).GetFaceWorkQueueCounts(modelVersion));
            if (generation != Volatile.Read(ref _pendingSummaryGeneration)) return;
            // A model switch may have happened while the query was running;
            // never let an old model overwrite the newly selected summary.
            if (!string.Equals(SelectedFaceModelVersion, modelVersion, StringComparison.OrdinalIgnoreCase))
                return;
            UnassignedSummary = $"待处理人脸 · {counts.Total}（待确认 {counts.Suggested} / 待命名 {counts.Candidate} / 待分类 {counts.Unassigned}）";
            await RefreshClassificationHistoryAsync();
            AppLogger.Info($"People pending summary refreshed: model={modelVersion ?? "default"}; total={counts.Total}; suggested={counts.Suggested}; candidate={counts.Candidate}; unassigned={counts.Unassigned}");
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"People pending summary refresh failed: {exception.Message}");
        }
    }

    private async Task RefreshPeopleDropdownAsync(long createdPersonId)
    {
        var selectedId = SelectedPerson?.Id;
        var values = _services.ServiceMode
            ? await _services.Gateway.ListPeopleLiveAsync()
            : await UiWork.ReadSnapshotAsync("People.Dropdown", _database, reader => new PeopleService(reader).GetAll().ToArray());
        _suppressPersonSelectionLoad = true;
        try
        {
            People.Clear();
            foreach (var person in values) People.Add(person);
            SelectedPerson = selectedId is long id ? People.FirstOrDefault(person => person.Id == id) : null;
            CandidateTargetPerson = People.FirstOrDefault(person => person.Id == createdPersonId);
        }
        finally { _suppressPersonSelectionLoad = false; }
    }

    private void SetDisplayedFaces(IEnumerable<UnassignedFaceViewModel> faces)
    {
        DisplayedFaces.Clear();
        foreach (var face in faces)
        {
            DisplayedFaces.Add(face);
            QueueDisplayedFaceThumbnail(face);
        }
    }

    internal void SetDisplayedFacePageActive(bool active)
    {
        if (_displayedFacePageActive == active) return;
        _displayedFacePageActive = active;
        if (!active)
        {
            ResetDisplayedThumbnailRequests();
            _displayedVisibleIndices = [];
            _displayedPrefetchLastIndex = -1;
        }
    }

    public void ScheduleDisplayedFaceThumbnails(IEnumerable<int>? visibleIndices = null, int? prefetchLastIndex = null)
    {
        if (_disposed || !_displayedFacePageActive) return;
        if (visibleIndices is not null)
        {
            var next = visibleIndices.ToArray();
            var changed = !_displayedVisibleIndices.SequenceEqual(next);
            if (changed)
            {
                _viewportRevision++;
                _warmOffset = 0;
                _warmPaused = false;
                _faceLookahead.Observe(next.DefaultIfEmpty(-1).Min(), next.Length);
            }
            _displayedViewportChangedAt = Stopwatch.GetTimestamp();
            if (changed && _displayedPrefetchCancellation is { } prefetch)
            {
                // Keep an in-flight crop when it moves into view.
                var promoted = next.Any(index => index >= 0 && index < DisplayedFaces.Count &&
                    _activeThumbnails.GetValueOrDefault(DisplayedFaces[index]) == prefetch);
                if (!promoted) prefetch.Cancel();
            }
            if (_displayedPrefetchCancellation is null && next.Length > 0
                && _displayedVisibleIndices.Length > 0 && !next.Intersect(_displayedVisibleIndices).Any())
            {
                ResetDisplayedThumbnailRequests();
            }
            _displayedVisibleIndices = next;
            _displayedPrefetchLastIndex = prefetchLastIndex ?? -1;
        }
        if (_viewportQueued) return;
        _viewportQueued = true;
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DispatchViewport));
    }

    private void OnDisplayedFacesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        if (args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Reset) return;
        _faceLookahead.Observe(-1, 0);
        ResetDisplayedThumbnailRequests();
        _displayedVisibleIndices = [];
        _displayedPrefetchLastIndex = -1;
    }

    private void ResetDisplayedThumbnailRequests()
    {
        _displayedThumbnailCancellation.Cancel();
        _displayedThumbnailCancellation.Dispose();
        _displayedThumbnailCancellation = new();
        _viewportRevision++;
    }

    private void QueueDisplayedFaceThumbnail(UnassignedFaceViewModel item, CancellationToken cancellationToken = default)
    {
        if (item.HasThumbnail) return;
        ScheduleDisplayedFaceThumbnails();
    }

    private void UpdateDisplayedFaces(IReadOnlyList<UnassignedFaceViewModel> items)
    {
        var incoming = items.Select(item => item.FaceId).ToHashSet();
        var existing = DisplayedFaces.ToDictionary(item => item.FaceId);
        for (var index = DisplayedFaces.Count - 1; index >= 0; index--)
            if (!incoming.Contains(DisplayedFaces[index].FaceId)) DisplayedFaces.RemoveAt(index);

        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (existing.TryGetValue(item.FaceId, out var current) && current.Record == item.Record)
            {
                if (index < DisplayedFaces.Count && ReferenceEquals(DisplayedFaces[index], current)) continue;
                DisplayedFaces.Move(DisplayedFaces.IndexOf(current), index);
            }
            else
            {
                if (current is not null) DisplayedFaces.Remove(current);
                DisplayedFaces.Insert(index, item);
            }
        }
        if (DisplayedFaces.Take(24).Any(item => item.HasThumbnail)) ReportThumbnailReady();
        ScheduleDisplayedFaceThumbnails();
    }

    private long _thumbnailTimingStarted;
    private string _thumbnailTimingVisit = "";

    internal void StartThumbnailTiming(long started, string visit)
    {
        _thumbnailTimingStarted = started;
        _thumbnailTimingVisit = visit;
        if (DisplayedFaces.Take(24).Any(item => item.HasThumbnail)) ReportThumbnailReady();
    }

    private void ReportThumbnailReady()
    {
        if (_thumbnailTimingStarted == 0) return;
        var elapsed = Stopwatch.GetElapsedTime(_thumbnailTimingStarted).TotalMilliseconds;
        _thumbnailTimingStarted = 0;
        AppLogger.Info($"GUI data timing; page=people; visit={_thumbnailTimingVisit}; stage=thumbnail-available; elapsedMs={elapsed:F0}");
    }

    private void DispatchViewport()
    {
        _viewportQueued = false;
        if (_disposed || !_displayedFacePageActive) return;
        var indices = _displayedVisibleIndices.Where(i => i >= 0 && i < DisplayedFaces.Count).ToArray();
        var visible = (indices.Length == 0 ? DisplayedFaces.Take(24) : indices.Select(i => DisplayedFaces[i])).ToHashSet();
        foreach (var (item, stop) in _activeThumbnails.ToArray())
            if (!visible.Contains(item) && stop != _displayedPrefetchCancellation) stop.Cancel();

        bool Pending(UnassignedFaceViewModel item) => !item.HasThumbnail && !item.IsThumbnailLoading
            && item.ThumbnailAttemptRevision != _viewportRevision;
        foreach (var item in visible.Where(Pending))
            _ = RunThumbnailAsync(item, false);
        if (indices.Length == 0 || _activeThumbnails.Count != 0) return;
        if (_displayedPrefetchLastIndex < 0) return;
        var first = indices.Min();
        var last = indices.Max();
        var span = last - first + 1;
        var near = _faceLookahead.Reverse ? 2 * span : Math.Max(0, _displayedPrefetchLastIndex - last);
        var busy = Services.ThumbnailLookahead.MemoryBusy || Services.ThumbnailLookahead.CpuBusy;
        if (_faceLookahead.Fast || busy) near = Math.Min(near, span);
        var ahead = _faceLookahead.Ahead(first, last, DisplayedFaces.Count, near)
            .Select(i => DisplayedFaces[i]).FirstOrDefault(Pending);
        if (ahead is not null) { _ = RunThumbnailAsync(ahead, true); return; }
        if (busy || _warmPaused || !_services.ServiceMode || _mediaGateway is null || _displayedPrefetchCancellation is not null) return;
        // Beyond the decoded window warm only the encrypted disk cache, one transfer at a time.
        var far = Math.Min(384, span * (_faceLookahead.Fast ? 3 : 5));
        while (near + _warmOffset < far)
        {
            var offset = near + ++_warmOffset;
            var index = _faceLookahead.Reverse ? first - offset : last + offset;
            if (index < 0 || index >= DisplayedFaces.Count) return;
            var item = DisplayedFaces[index];
            if (!Pending(item)) continue;
            _ = WarmFaceDiskAsync(item.Record);
            return;
        }
    }

    private async Task WarmFaceDiskAsync(UnassignedFaceRecord face)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_displayedThumbnailCancellation.Token);
        _displayedPrefetchCancellation = stop;
        try
        {
            var idle = TimeSpan.FromMilliseconds(1200) - Stopwatch.GetElapsedTime(_displayedViewportChangedAt);
            if (idle > TimeSpan.Zero) await Task.Delay(idle, stop.Token);
            if (Services.ThumbnailLookahead.MemoryBusy || Services.ThumbnailLookahead.CpuBusy ||
                _services.RemoteThumbnails.Busy || !_services.RemoteThumbnails.CanWarmDisk())
            {
                _warmPaused = true;
                return;
            }
            await _services.RemoteThumbnails.GetOrDownloadAsync(FaceCacheRecord(face),
                ct => _mediaGateway!.OpenFaceThumbnailAsync(face.FaceId, cancellationToken: ct), stop.Token, prefetch: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!stop.IsCancellationRequested) _warmPaused = true;
            AppLogger.Info($"Face disk prefetch paused; errorType={error.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_displayedPrefetchCancellation, stop)) _displayedPrefetchCancellation = null;
            ScheduleDisplayedFaceThumbnails();
        }
    }

    private async Task RunThumbnailAsync(UnassignedFaceViewModel item, bool prefetch)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_displayedThumbnailCancellation.Token);
        _activeThumbnails.Add(item, stop);
        if (prefetch) _displayedPrefetchCancellation = stop;
        var started = Stopwatch.GetTimestamp();
        item.IsThumbnailLoading = true;
        item.ThumbnailAttemptRevision = _viewportRevision;
        try
        {
            if (prefetch)
            {
                var idle = TimeSpan.FromMilliseconds(350) - Stopwatch.GetElapsedTime(_displayedViewportChangedAt);
                if (idle > TimeSpan.Zero) await Task.Delay(idle, stop.Token);
            }
            await LoadDisplayedFaceThumbnailAsync(item, stop.Token, prefetch);
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            item.ThumbnailAttemptRevision = -1;
        }
        catch (Exception exception)
        {
            AppLogger.Warn($"People thumbnail unavailable; errorType={exception.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_displayedPrefetchCancellation, stop)) _displayedPrefetchCancellation = null;
            _activeThumbnails.Remove(item);
            item.IsThumbnailLoading = false;
            var outcome = item.HasThumbnail ? "ready" : stop.IsCancellationRequested ? "canceled" : "unavailable";
            AppLogger.Info($"People thumbnail; outcome={outcome}; prefetch={prefetch}; elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
            ScheduleDisplayedFaceThumbnails();
        }
    }

    private async Task LoadDisplayedFaceThumbnailAsync(UnassignedFaceViewModel item, CancellationToken cancellationToken = default, bool prefetch = false)
    {
        var attempts = prefetch ? 1 : 3;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (!DisplayedFaces.Contains(item)) return;
            FaceThumbnailResult image;
            var deferMiss = TimeSpan.FromMilliseconds(180) - Stopwatch.GetElapsedTime(_displayedViewportChangedAt);
            try { image = await GetFaceThumbnailAsync(item.Record, cancellationToken, prefetch, deferMiss); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                image = new(null, null, true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!DisplayedFaces.Contains(item)) return;
            if (image.Bitmap is not null || image.Path is not null)
            {
                item.SetThumbnail(image.Path, image.Bitmap);
                ReportThumbnailReady();
                return;
            }
            if (!image.Retryable || attempt == attempts) return;
            await Task.Delay(TimeSpan.FromMilliseconds(750 * attempt), cancellationToken);
        }
    }
}

public enum DisplayedFaceCollectionKind
{
    None,
    NamedPerson,
    CandidateCluster,
    SuggestedGroup,
    Unassigned,
    Ignored
}

public sealed partial class SuggestedPersonGroupViewModel(SuggestedPersonGroupRecord record) : ObservableObject
{
    public SuggestedPersonGroupRecord Record { get; } = record;
    private readonly List<UnassignedFaceRecord> _faces = record.Faces.ToList();
    public IReadOnlyList<UnassignedFaceRecord> Faces => _faces;
    public int FaceCount => _faces.Count;
    public string GroupTitle => Record.IsAssignmentConflict ? Record.PersonName : $"推荐为 {Record.PersonName}";
    public bool CanConfirmWholeGroup => !Record.IsAssignmentConflict;
    public string Summary => Record.IsAssignmentConflict ? $"冲突人脸 · {FaceCount} 张" : $"{Record.PersonName} · {FaceCount} 张高相似待确认";

    public void RemoveFaces(IReadOnlySet<long> faceIds)
    {
        if (_faces.RemoveAll(face => faceIds.Contains(face.FaceId)) == 0) return;
        OnPropertyChanged(nameof(Faces));
        OnPropertyChanged(nameof(FaceCount));
        OnPropertyChanged(nameof(Summary));
    }
}

public partial class UnassignedFaceViewModel(UnassignedFaceRecord record, string? initialThumbnailPath = null) : ObservableObject
{
    internal long ThumbnailAttemptRevision { get; set; } = -1;
    private IReadOnlyList<UnassignedFaceViewModel>? _burstOperationFaces;
    private Action<UnassignedFaceViewModel>? _toggleBurst;
    public UnassignedFaceRecord Record { get; } = record;
    public long FaceId => Record.FaceId;
    public string ImagePath => Record.ImagePath;
    public int Ordinal => Record.Ordinal + 1;
    public float Confidence => Record.Confidence;
    public string SuggestedText => Record.AssignmentState switch
    {
        _ when HasAssignmentConflict => "",
        "confirmed" when Record.SuggestedPersonName is not null => $"已归类：{Record.SuggestedPersonName}",
        "suggested" when Record.SuggestedPersonName is not null => $"可能是：{Record.SuggestedPersonName}",
        _ => "未归类"
    };
    public IReadOnlyList<UnassignedFaceViewModel> BurstOperationFaces => _burstOperationFaces ?? [this];
    public bool IsBurstStack => BurstOperationFaces.Count > 1;
    public int BurstCount => BurstOperationFaces.Select(face => face.Record.ImageId).Distinct().Count();
    public string BurstBadge => IsBurstStack ? $"连拍 · {BurstCount} 张" : "";
    public string BurstToggleText => IsBurstExpanded ? "−" : "+";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BurstToggleText))]
    private bool _isBurstExpanded;

    public void ConfigureBurst(IReadOnlyList<UnassignedFaceViewModel> members, Action<UnassignedFaceViewModel> toggle)
    {
        _burstOperationFaces = members;
        _toggleBurst = toggle;
        OnPropertyChanged(nameof(BurstOperationFaces));
        OnPropertyChanged(nameof(IsBurstStack));
        OnPropertyChanged(nameof(BurstCount));
        OnPropertyChanged(nameof(BurstBadge));
    }

    [RelayCommand]
    private void ToggleBurst() => _toggleBurst?.Invoke(this);

    [ObservableProperty]
    private string? _faceThumbnailPath = initialThumbnailPath;

    [ObservableProperty]
    private BitmapImage? _faceThumbnailBitmap;

    public object? FaceThumbnailSource => (object?)FaceThumbnailBitmap ?? FaceThumbnailPath;
    partial void OnFaceThumbnailPathChanged(string? value) => OnPropertyChanged(nameof(FaceThumbnailSource));
    partial void OnFaceThumbnailBitmapChanged(BitmapImage? value) => OnPropertyChanged(nameof(FaceThumbnailSource));
    public void SetThumbnail(string? path, BitmapImage? bitmap) { FaceThumbnailPath = path; FaceThumbnailBitmap = bitmap; }

    [ObservableProperty]
    private bool _isThumbnailLoading;
    public bool HasThumbnail => FaceThumbnailBitmap is not null || !string.IsNullOrWhiteSpace(FaceThumbnailPath);

    public bool HasAssignmentConflict => Record.ManualPersonId.HasValue;
    public string ManualConflictLabel => $"人工 · {Record.ManualPersonName}";
    public string ModelConflictLabel => $"模型 · {Record.SuggestedPersonName}";
    public bool CanResolveConflict => !IsResolvingConflict;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResolveConflict))]
    private bool _isResolvingConflict;

    [ObservableProperty]
    private bool _isAutomaticSuggestion = string.Equals(record.AssignmentState, "suggested", StringComparison.Ordinal);
}

public partial class CandidateClusterViewModel(FaceCandidateClusterRecord record) : ObservableObject
{
    public FaceCandidateClusterRecord Record { get; } = record;
    private readonly List<UnassignedFaceRecord> _faces = record.Faces.ToList();
    public IReadOnlyList<UnassignedFaceRecord> Faces => _faces;
    public int FaceCount => _faces.Count;
    public string Summary => $"候选人物 · {FaceCount} 张脸";

    public void RemoveFaces(IReadOnlySet<long> faceIds)
    {
        if (_faces.RemoveAll(face => faceIds.Contains(face.FaceId)) == 0) return;
        OnPropertyChanged(nameof(Faces));
        OnPropertyChanged(nameof(FaceCount));
        OnPropertyChanged(nameof(Summary));
    }

    [ObservableProperty]
    private string? _representativeThumbnailPath;

    [ObservableProperty]
    private BitmapImage? _representativeThumbnailBitmap;
    public object? RepresentativeThumbnailSource => (object?)RepresentativeThumbnailBitmap ?? RepresentativeThumbnailPath;
    partial void OnRepresentativeThumbnailPathChanged(string? value) => OnPropertyChanged(nameof(RepresentativeThumbnailSource));
    partial void OnRepresentativeThumbnailBitmapChanged(BitmapImage? value) => OnPropertyChanged(nameof(RepresentativeThumbnailSource));
    public void SetRepresentativeThumbnail(string? path, BitmapImage? bitmap)
    { RepresentativeThumbnailPath = path; RepresentativeThumbnailBitmap = bitmap; }
}
