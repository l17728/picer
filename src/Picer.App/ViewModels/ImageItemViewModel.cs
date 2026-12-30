using System.IO;
using System.Globalization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Picer.Core.Models;
using Picer.Core.Video;
using Picer.Core.Logging;

namespace Picer.App.ViewModels;

public partial class ImageItemViewModel : ObservableObject
{
    private readonly ClientServices _services;
    private static readonly Picer.Core.Gateway.ThumbnailWorkScheduler ThumbnailLoadGate = new();
    private static readonly Picer.Core.Gateway.ThumbnailWorkScheduler CachedThumbnailLoadGate = new(4, 1);
    private readonly ImageRecord _record;
    private string? _previewPath;
    private readonly Func<VideoRecord, CancellationToken, Task<string?>>? _videoPreviewLoader;
    private BitmapImage? _thumbnail;
    private bool _isLoadingThumbnail;
    private bool _isWarmingThumbnail;
    private bool _localThumbnailWarm;
    private int _thumbnailCacheState;
    private CancellationTokenSource? _thumbnailWarmCts;
    private bool _thumbnailPrefetch;
    private bool _thumbnailPaused;
    private readonly Picer.Core.Gateway.ThumbnailRetryTracker _thumbnailRetries = new();
    public bool CanRetryThumbnail => _thumbnailRetries.CanRetry(Id, DateTimeOffset.UtcNow);
    private CancellationTokenSource? _thumbnailCts;
    private CancellationToken _pageCancellation;

    public ImageItemViewModel(ImageRecord record, CancellationToken pageCancellation = default, ClientServices? services = null)
    {
        _record = record;
        _services = services ?? new();
        _pageCancellation = pageCancellation;
    }

    public ImageItemViewModel(VideoRecord video, string? previewPath,
        Func<VideoRecord, CancellationToken, Task<string?>>? videoPreviewLoader = null,
        CancellationToken pageCancellation = default, ClientServices? services = null)
    {
        VideoRecord = video;
        _previewPath = previewPath;
        _videoPreviewLoader = videoPreviewLoader;
        _services = services ?? new();
        _pageCancellation = pageCancellation;
        _record = new ImageRecord
        {
            Id = -video.Id, SourceId = video.SourceId, Path = video.Path, FileSize = video.FileSize,
            Sha256 = video.Sha256, ModifiedUtc = video.ModifiedUtc, TakenUtc = video.TakenUtc, Width = video.Width, Height = video.Height,
            Gps = video.Gps, Status = video.Status == "active" ? ImageStatus.Active : ImageStatus.Missing
        };
    }

    public long Id => _record.Id;
    public ImageRecord Record => _record;
    public VideoRecord? VideoRecord { get; }
    public bool IsVideo => VideoRecord is not null;
    public string MediaBadge => IsVideo ? "▶ 视频" : "图片";
    public string Path => _record.Path;
    public string FileName => System.IO.Path.GetFileName(_record.Path);
    [ObservableProperty]
    private string _recallEvidence = "";
    public bool IsMissing => _record.Status == ImageStatus.Missing;
    public bool IsTimelineAnchor => false;
    public ObservableCollection<ImageItemViewModel> BurstMembers { get; } = [];
    public bool IsBurstStack => BurstMembers.Count > 1;
    public int BurstCount => Math.Max(1, BurstMembers.Count);
    public string BurstBadge => IsBurstStack ? $"连拍 · {BurstCount} 张" : "";
    public string BurstToggleText => IsBurstExpanded ? "−" : "+";
    public string BurstTimeRange { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BurstToggleText))]
    private bool _isBurstExpanded;

    public void ConfigureBurst(IReadOnlyList<ImageRecord> records, DateTime startedUtc, DateTime endedUtc)
    {
        BurstMembers.Clear();
        foreach (var record in records) BurstMembers.Add(new ImageItemViewModel(record, _pageCancellation, _services));
        BurstTimeRange = $"{startedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} – {endedUtc.ToLocalTime():HH:mm:ss}";
        OnPropertyChanged(nameof(IsBurstStack));
        OnPropertyChanged(nameof(BurstCount));
        OnPropertyChanged(nameof(BurstBadge));
        OnPropertyChanged(nameof(BurstTimeRange));
    }

    [RelayCommand]
    private void ToggleBurst() => IsBurstExpanded = !IsBurstExpanded;
    public DateTime EffectiveTime => (_record.TakenUtc ?? _record.CreatedUtc ?? _record.ModifiedUtc).ToLocalTime();

    [ObservableProperty]
    private string _timelineAnchor = "";

    public void SetTimelineGranularity(int granularity)
    {
        var time = EffectiveTime;
        TimelineAnchor = granularity switch
        {
            1 => $"{ISOWeek.GetYear(time)} 年 第 {ISOWeek.GetWeekOfYear(time):00} 周",
            2 => time.ToString("yyyy 年 MM 月"),
            3 => time.ToString("yyyy 年"),
            _ => time.ToString("yyyy 年 MM 月 dd 日")
        };
    }

    public string InfoText
    {
        get
        {
            var parts = new List<string>();
            if (_record.Width > 0 && _record.Height > 0)
                parts.Add($"{_record.Width}x{_record.Height}");
            if (_record.FileSize > 0)
                parts.Add(FormatSize(_record.FileSize));
            if (_record.TakenUtc is not null)
                parts.Add(_record.TakenUtc.Value.ToLocalTime().ToString("yyyy-MM-dd"));
            if (VideoRecord?.DurationSeconds is double duration)
                parts.Add(TimeSpan.FromSeconds(duration).ToString(duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss"));
            return string.Join("  ", parts);
        }
    }

    public BitmapImage? Thumbnail
    {
        get
        {
            if (_thumbnail is null && !_isLoadingThumbnail && !_thumbnailPaused) EnsureThumbnailLoad();
            return _thumbnail;
        }
    }

    public bool HasThumbnail => _thumbnail is not null;
    public bool IsThumbnailLoading => _isLoadingThumbnail;
    public bool IsThumbnailWarming => Volatile.Read(ref _isWarmingThumbnail);
    public bool IsThumbnailCached
    {
        get
        {
            if (_thumbnail is not null) return true;
            if (!_services.ServiceMode) return Volatile.Read(ref _localThumbnailWarm);
            var state = Volatile.Read(ref _thumbnailCacheState);
            if (state != 0) return state == 1;
            var cached = _services.RemoteThumbnails.TryGet(_record) is not null;
            Interlocked.CompareExchange(ref _thumbnailCacheState, cached ? 1 : 2, 0);
            return Volatile.Read(ref _thumbnailCacheState) == 1;
        }
    }

    internal void ReusePhotoThumbnail(ImageItemViewModel previous)
    {
        if (IsVideo || previous.IsVideo || previous._thumbnail is null) return;
        var old = previous.Record;
        if (old.Id == _record.Id && old.SourceId == _record.SourceId && old.Path == _record.Path &&
            old.ModifiedUtc == _record.ModifiedUtc && old.FileSize == _record.FileSize &&
            old.ContentSha256 == _record.ContentSha256 && old.Sha256 == _record.Sha256 && old.ThumbPath == _record.ThumbPath)
            _thumbnail = previous._thumbnail;
    }

    internal bool TryReuseMediaRow(ImageItemViewModel next, CancellationToken pageCancellation)
    {
        if (VideoRecord != next.VideoRecord || !SameRecord(Record, next.Record) || BurstTimeRange != next.BurstTimeRange ||
            BurstMembers.Count != next.BurstMembers.Count ||
            BurstMembers.Zip(next.BurstMembers).Any(pair => !SameRecord(pair.First.Record, pair.Second.Record)))
            return false;
        SetSearchPageCancellation(pageCancellation);
        foreach (var member in BurstMembers) member.SetSearchPageCancellation(pageCancellation);
        return true;
    }

    private void SetSearchPageCancellation(CancellationToken cancellation)
    {
        _pageCancellation = cancellation;
        if (_thumbnail is null && !_isLoadingThumbnail) OnPropertyChanged(nameof(Thumbnail));
    }

    private static bool SameRecord(ImageRecord a, ImageRecord b) =>
        a.Id == b.Id && a.SourceId == b.SourceId && a.Path == b.Path && a.FileSize == b.FileSize &&
        a.ModifiedUtc == b.ModifiedUtc && a.CreatedUtc == b.CreatedUtc && a.Sha256 == b.Sha256 &&
        a.ContentSha256 == b.ContentSha256 && a.Width == b.Width && a.Height == b.Height && a.TakenUtc == b.TakenUtc &&
        a.Camera == b.Camera && a.Gps == b.Gps && a.ThumbPath == b.ThumbPath && a.Status == b.Status &&
        a.IndexedUtc == b.IndexedUtc && a.AverageHash == b.AverageHash && a.DifferenceHash == b.DifferenceHash;


    public void EnsureThumbnailLoad()
    {
        if (_thumbnail is not null) return;
        _thumbnailPaused = false;
        Volatile.Write(ref _thumbnailPrefetch, false);
        ThumbnailLoadGate.RefreshPriorities();
        if (_services.ServiceMode) _services.RemoteThumbnails.Promote(_record);
        if (!_isLoadingThumbnail && CanRetryThumbnail) LoadThumbnailAsync(priorityToken: null);
    }

    /// <summary>Starts a best-effort background load for the next viewport.</summary>
    public void PrefetchThumbnail()
    {
        if (_thumbnail is not null || _isLoadingThumbnail || IsThumbnailWarming || !CanRetryThumbnail) return;
        _thumbnailWarmCts?.Dispose();
        _thumbnailWarmCts = CancellationTokenSource.CreateLinkedTokenSource(_pageCancellation);
        Volatile.Write(ref _isWarmingThumbnail, true);
        if (_services.ServiceMode) _ = WarmRemoteThumbnailAsync(_thumbnailWarmCts);
        else _ = WarmLocalThumbnailAsync(_thumbnailWarmCts);
    }

    public void CancelThumbnailPrefetch()
    {
        if (Volatile.Read(ref _thumbnailPrefetch)) _thumbnailCts?.Cancel();
        _thumbnailWarmCts?.Cancel();
    }

    private async Task WarmRemoteThumbnailAsync(CancellationTokenSource owner)
    {
        try
        {
            Task<Stream?> OpenRemote(CancellationToken token) => !IsVideo
                ? _services.Gateway.OpenThumbnailAsync(_record.Id, token)
                : _services.Gateway is Picer.Core.Gateway.IMediaAssetGateway media && VideoRecord is { } videoRecord
                    ? media.OpenVideoThumbnailAsync(videoRecord.Id, cancellationToken: token)
                    : Task.FromResult<Stream?>(null);
            var cached = await _services.RemoteThumbnails.GetOrDownloadAsync(
                _record, OpenRemote, owner.Token, prefetch: true).ConfigureAwait(false);
            if (cached is null) _thumbnailRetries.RecordFailure(Id, DateTimeOffset.UtcNow);
            else
            {
                Volatile.Write(ref _thumbnailCacheState, 1);
                _thumbnailRetries.RecordSuccess(Id);
            }
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!owner.IsCancellationRequested)
            {
                _thumbnailRetries.RecordFailure(Id, DateTimeOffset.UtcNow);
                AppLogger.Info($"Thumbnail cache warm failed; errorType={exception.GetType().Name}");
            }
        }
        finally
        {
            if (ReferenceEquals(_thumbnailWarmCts, owner))
            {
                _thumbnailWarmCts = null;
                Volatile.Write(ref _isWarmingThumbnail, false);
            }
            owner.Dispose();
        }
    }

    private async Task WarmLocalThumbnailAsync(CancellationTokenSource owner)
    {
        try
        {
            var path = !string.IsNullOrWhiteSpace(_previewPath) && File.Exists(_previewPath)
                ? _previewPath
                : !string.IsNullOrWhiteSpace(_record.ThumbPath) && File.Exists(_record.ThumbPath)
                    ? _record.ThumbPath
                    : null;
            if (path is null)
            {
                Volatile.Write(ref _localThumbnailWarm, true);
                return;
            }

            await Task.Run(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                var buffer = new byte[64 * 1024];
                while (stream.Read(buffer, 0, buffer.Length) > 0) owner.Token.ThrowIfCancellationRequested();
            }, owner.Token).ConfigureAwait(false);
            Volatile.Write(ref _localThumbnailWarm, true);
            _thumbnailRetries.RecordSuccess(Id);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!owner.IsCancellationRequested)
            {
                _thumbnailRetries.RecordFailure(Id, DateTimeOffset.UtcNow);
                AppLogger.Info($"Local thumbnail disk warm failed; id={Id}; errorType={exception.GetType().Name}");
            }
        }
        finally
        {
            if (ReferenceEquals(_thumbnailWarmCts, owner))
            {
                _thumbnailWarmCts = null;
                Volatile.Write(ref _isWarmingThumbnail, false);
            }
            owner.Dispose();
        }
    }

    public void PauseThumbnailLoad()
    {
        _thumbnailPaused = true;
        Volatile.Write(ref _thumbnailPrefetch, true);
        _thumbnailCts?.Cancel();
    }

    public void SetVideoPreviewPath(string path)
    {
        if (!IsVideo || string.IsNullOrWhiteSpace(path)) return;
        _previewPath = path;
        Volatile.Write(ref _localThumbnailWarm, false);
        _thumbnail = null;
        _isLoadingThumbnail = false;
        OnPropertyChanged(nameof(Thumbnail));
    }

    private async void LoadThumbnailAsync(CancellationToken? priorityToken)
    {
        if (_isLoadingThumbnail) return;
        _isLoadingThumbnail = true;
        _thumbnailCts?.Dispose();
        var cts = _thumbnailCts = priorityToken is { } priority
            ? CancellationTokenSource.CreateLinkedTokenSource(_pageCancellation, priority)
            : CancellationTokenSource.CreateLinkedTokenSource(_pageCancellation);
        IDisposable? slot = null;
        using var trace = new Picer.Core.Logging.MediaReadTrace("gui-thumbnail", _record.Id);
        trace.Mark("queued");

        try
        {
            var persistent = _services.ServiceMode ? _services.RemoteThumbnails.TryGet(_record) : null;
            trace.Mark(persistent is null ? "disk_miss" : "disk_hit");
            var scheduler = persistent is null ? ThumbnailLoadGate : CachedThumbnailLoadGate;
            slot = await scheduler.EnterAsync(() => !Volatile.Read(ref _thumbnailPrefetch), cts.Token);
            trace.Mark("admitted");
            var imagePaths = persistent is null ? await Task.Run(GetImagePaths, cts.Token) : new[] { persistent };
            trace.Mark("paths_ready");
            if (imagePaths.Count == 0 && VideoRecord is { } video && _videoPreviewLoader is not null)
            {
                _previewPath = await _videoPreviewLoader(video, cts.Token);
                Volatile.Write(ref _localThumbnailWarm, false);
                imagePaths = await Task.Run(GetImagePaths, cts.Token);
            }
            Task<Stream?> OpenRemote(CancellationToken token) => !IsVideo
                ? _services.Gateway.OpenThumbnailAsync(_record.Id, token)
                : _services.Gateway is Picer.Core.Gateway.IMediaAssetGateway media && VideoRecord is { } videoRecord
                    ? media.OpenVideoThumbnailAsync(videoRecord.Id, cancellationToken: token)
                    : Task.FromResult<Stream?>(null);
            var bi = _services.ServiceMode && (persistent is not null || imagePaths.Count == 0)
                ? await Picer.App.Services.ThumbnailBitmapLoader.LoadRemoteAsync(_services.RemoteThumbnails, _record,
                    OpenRemote, cts.Token, prefetch: Volatile.Read(ref _thumbnailPrefetch))
                : await Task.Run(() =>
            {
                cts.Token.ThrowIfCancellationRequested();
                foreach (var imagePath in imagePaths)
                {
                    try
                    {
                        return Picer.App.Services.ThumbnailBitmapLoader.Load(imagePath);
                    }
                    catch (Exception exception)
                    {
                        trace.Failure(exception);
                    }
                }
                return null;
            }, cts.Token);

            if (bi is not null && !cts.IsCancellationRequested)
            {
                trace.Mark("decoded");
                _thumbnail = bi;
                OnPropertyChanged(nameof(Thumbnail));
                trace.Mark("display_notified");
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException exception)
        {
            trace.Failure(exception);
            AppLogger.Warn($"Thumbnail load failed; id={_record.Id}; error={exception.GetType().Name}");
        }
        catch (UnauthorizedAccessException exception)
        {
            trace.Failure(exception);
            AppLogger.Warn($"Thumbnail load denied; id={_record.Id}; error={exception.GetType().Name}");
        }
        catch (Exception exception)
        {
            trace.Failure(exception);
            AppLogger.Warn($"Thumbnail load failed; id={_record.Id}; error={exception.GetType().Name}");
        }
        finally
        {
            trace.Mark(cts.IsCancellationRequested ? "cancelled" : _thumbnail is null ? "empty" : "completed");
            slot?.Dispose();
            if (ReferenceEquals(_thumbnailCts, cts))
            {
                _isLoadingThumbnail = false;
                if (_thumbnail is not null) _thumbnailRetries.RecordSuccess(Id);
                else if (!cts.IsCancellationRequested) _thumbnailRetries.RecordFailure(Id, DateTimeOffset.UtcNow);
                if (_thumbnail is null && cts.IsCancellationRequested && !_thumbnailPaused &&
                    !_thumbnailPrefetch && !_pageCancellation.IsCancellationRequested)
                    EnsureThumbnailLoad();
            }
        }
    }

    public void CancelThumbnailLoad() => PauseThumbnailLoad();

    private IReadOnlyList<string> GetImagePaths()
    {
        var paths = new List<string>(2);
        if (IsVideo && !string.IsNullOrWhiteSpace(_previewPath) && File.Exists(_previewPath)) paths.Add(_previewPath);
        if (!string.IsNullOrWhiteSpace(_record.ThumbPath) && File.Exists(_record.ThumbPath))
            paths.Add(_record.ThumbPath);
        if (!IsVideo && File.Exists(_record.Path) && !paths.Contains(_record.Path, StringComparer.OrdinalIgnoreCase))
            paths.Add(_record.Path);
        return paths;
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.#} {units[unit]}";
    }
}
