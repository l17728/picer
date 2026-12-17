using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Picer.Core.Data;
using Picer.Core.Gateway;
using Picer.Core.Logging;
using Picer.Core.Search;
using Picer.App.Infrastructure;

namespace Picer.App.ViewModels;

public partial class SemanticViewModel : ObservableObject
{
    private readonly ClientServices _services;
    [ObservableProperty]
    private ObservableCollection<TagItemViewModel> _tags = new();

    [ObservableProperty]
    private TagItemViewModel? _selectedTag;

    [ObservableProperty]
    private ObservableCollection<AlbumItemViewModel> _albums = new();

    [ObservableProperty]
    private AlbumItemViewModel? _selectedAlbum;

    [ObservableProperty]
    private string _newTagName = "";

    [ObservableProperty]
    private string _newAlbumName = "";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private ObservableCollection<SuggestedTagVM> _suggestions = new();

    [ObservableProperty]
    private long _currentImageId = 0;
    private IReadOnlyList<long> _selectedImageIds = [];
    public string SelectionSummary => _selectedImageIds.Count == 0
        ? "尚未选中可索引图片。请先在“目录浏览”或“搜索结果”中选择图片，再到这里添加标签、查看建议或加入相册。"
        : $"当前已选择 {_selectedImageIds.Count} 张图片；新标签会批量应用到这些图片。";

    private readonly PicerDatabase _db;
    private readonly Action? _changed;
    private CancellationTokenSource? _selectionCancellation;
    private int _initialized;

    public SemanticViewModel(PicerDatabase db, Action? changed = null, ClientServices? services = null)
    {
        _services = services ?? new();
        _db = db;
        _changed = changed;
    }

    public async Task InitializePageAsync()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
        IsBusy = true;
        StatusText = "正在加载标签与相册…";
        await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        try
        {
        var snapshot = await UiWork.ReadSnapshotAsync("Semantic.Catalog", _db, reader => (
            Tags: SemanticEngine.GetTags(reader).ToArray(), Albums: SemanticEngine.GetAlbums(reader).ToArray(),
            Queue: reader.GetManualCatalogQueueCounts()));
        UpdateTags(snapshot.Tags);
        UpdateAlbums(snapshot.Albums);
            StatusText = $"已加载 {Tags.Count} 个标签、{Albums.Count} 个相册";
            if (snapshot.Queue.Pending > 0 || snapshot.Queue.Review > 0)
                StatusText += $" · 待提交 {snapshot.Queue.Pending} / 需复核 {snapshot.Queue.Review}";
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _initialized, 0);
            AppLogger.Error("Tag and album initial load failed", exception);
            StatusText = "标签与相册加载失败，请刷新后重试";
        }
        finally { IsBusy = false; }
    }

    public void SetCurrentImage(long imageId)
    {
        CurrentImageId = imageId;
        Suggestions.Clear();
        _selectionCancellation?.Cancel();
        if (imageId <= 0) return;
        var cancellation = _selectionCancellation = new CancellationTokenSource();
        _ = LoadSuggestionsAsync(imageId, cancellation.Token);
    }

    private async Task LoadSuggestionsAsync(long imageId, CancellationToken cancellationToken)
    {
        try
        {
            var suggestions = await UiWork.ReadSnapshotAsync("Semantic.Suggestions", _db, reader =>
            {
                var local = SemanticEngine.ExtractAISuggestions(reader, imageId).ToList();
                foreach (var name in new Picer.Core.Vision.CloudVisionRepository(reader).GetSuggestedTags(imageId)
                             .Where(name => local.All(existing => !string.Equals(existing.TagName, name, StringComparison.OrdinalIgnoreCase))))
                    local.Add(new SuggestedTag(name, Confidence.Medium));
                var excluded = SemanticEngine.GetExcludedSuggestionNames(reader, imageId);
                return local.Where(suggestion => !excluded.Contains(suggestion.TagName)).ToArray();
            }, cancellationToken);
            if (cancellationToken.IsCancellationRequested || CurrentImageId != imageId) return;
            foreach (var s in suggestions)
            {
                if (cancellationToken.IsCancellationRequested || CurrentImageId != imageId) return;
                var item = new SuggestedTagVM(s);
                item.OnAccept = name => AcceptSuggestionAsync(imageId, name);
                item.OnReject = name => RejectSuggestionAsync(imageId, name);
                Suggestions.Add(item);
                await Task.Yield();
            }
        }
        catch (OperationCanceledException) { }
    }

    public void SetSelection(IEnumerable<long> imageIds)
    {
        _selectedImageIds = imageIds.Where(id => id > 0).Distinct().ToArray();
        OnPropertyChanged(nameof(SelectionSummary));
        SetCurrentImage(_selectedImageIds.FirstOrDefault());
    }

    public void LoadTags() => UpdateTags(SemanticEngine.GetTags(_db));

    public void LoadAlbums() => UpdateAlbums(SemanticEngine.GetAlbums(_db));

    private void UpdateTags(IEnumerable<Tag> tags)
    {
        var selected = SelectedTag?.Tag.Id;
        var existing = Tags.ToDictionary(item => item.Tag.Id);
        var rows = tags.Select(tag => existing.TryGetValue(tag.Id, out var item) &&
            item.Tag.Name == tag.Name && item.Tag.CreatedUtc == tag.CreatedUtc ? item : new TagItemViewModel(tag)).ToArray();
        UiWork.ReconcileRows(Tags, rows);
        SelectedTag = selected is long id ? Tags.FirstOrDefault(item => item.Tag.Id == id) : null;
    }

    private void UpdateAlbums(IEnumerable<Album> albums)
    {
        var selected = SelectedAlbum?.Album.Id;
        var existing = Albums.ToDictionary(item => item.Album.Id);
        var rows = albums.Select(album => existing.TryGetValue(album.Id, out var item) && item.Album.Name == album.Name &&
            item.Album.CreatedUtc == album.CreatedUtc && item.Album.CreatorId == album.CreatorId &&
            item.Album.Description == album.Description ? item : new AlbumItemViewModel(album)).ToArray();
        UiWork.ReconcileRows(Albums, rows);
        SelectedAlbum = selected is long id ? Albums.FirstOrDefault(item => item.Album.Id == id) : null;
    }

    [RelayCommand]
    private async Task RefreshCatalogAsync()
    {
        if (IsBusy) return;
        var started = Stopwatch.GetTimestamp();
        IsBusy = true;
        try
        {
            var snapshot = await UiWork.ReadSnapshotAsync("Semantic.Catalog", _db,
                reader => (Tags: SemanticEngine.GetTags(reader).ToArray(), Albums: SemanticEngine.GetAlbums(reader).ToArray(),
                    Queue: reader.GetManualCatalogQueueCounts()));
            UpdateTags(snapshot.Tags);
            UpdateAlbums(snapshot.Albums);
            StatusText = $"已刷新 {Tags.Count} 个标签、{Albums.Count} 个相册";
            if (snapshot.Queue.Pending > 0 || snapshot.Queue.Review > 0)
                StatusText += $" · 待提交 {snapshot.Queue.Pending} / 需复核 {snapshot.Queue.Review}";
            AppLogger.Info($"GUI data timing; page=catalog; stage=refresh-completed; elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
        }
        catch (Exception exception)
        {
            AppLogger.Error("Tag and album refresh failed", exception);
            StatusText = "标签与相册刷新失败，请重试";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task AddTagAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTagName))
            return;

        try
        {
            var name = NewTagName.Trim();
            var imageIds = _selectedImageIds.ToArray();
            if (!await CommitCatalogAsync(new("create-tag-album", name, imageIds),
                () => SemanticEngine.AddTagWithAlbum(_db, name, imageIds))) return;
            NewTagName = "";
            StatusText = $"已保存用户标签「{name}」及同名相册，关联 {imageIds.Length} 张图片";
            _changed?.Invoke();
        }
        catch (Exception ex) when (ex.Message.Contains("UNIQUE"))
        {
            StatusText = "标签已存在";
        }
    }

    [RelayCommand]
    private async Task AddAlbumAsync()
    {
        if (string.IsNullOrWhiteSpace(NewAlbumName))
        {
            StatusText = "请输入相册名称";
            return;
        }
        var name = NewAlbumName.Trim();
        if (!await CommitCatalogAsync(new("create-album", name, []), () => SemanticEngine.AddAlbum(_db, name))) return;
        SelectedAlbum = Albums.LastOrDefault(item => item.Album.Name == name);
        NewAlbumName = "";
        StatusText = $"已保存相册「{name}」";
        _changed?.Invoke();
    }

    [RelayCommand]
    private async Task DeleteSelectedTagAsync()
    {
        if (SelectedTag is null)
            return;

        var selected = SelectedTag;
        var linkedAlbumName = SemanticEngine.FindAlbumByName(_db, selected.Tag.Name) is { Description: SemanticEngine.TagAlbumDescription } ? selected.Tag.Name : null;
        var confirmation = linkedAlbumName is null
            ? $"确定删除标签 '{selected.Tag.Name}' 吗？"
            : $"确定删除标签 '{selected.Tag.Name}' 吗？同名相册“{linkedAlbumName}”及其图片关联也会一并删除。";;
        var result = MessageBox.Show(confirmation,
            "删除标签", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes)
            return;

        var albumDeleted = await UiWork.RunDatabaseAsync(() => SemanticEngine.DeleteTagWithLinkedAlbum(_db, selected.Tag.Id));
        Tags.Remove(selected);
        if (albumDeleted) LoadAlbums();
        StatusText = albumDeleted ? $"标签及同名相册已删除：{selected.Tag.Name}" : "标签已删除";
        _changed?.Invoke();
    }

    [RelayCommand]
    private async Task AddToAlbumAsync()
    {
        if (SelectedAlbum is null || CurrentImageId <= 0)
        {
            StatusText = "请先选择相册和图片";
            return;
        }

        await UiWork.RunDatabaseAsync(() => SemanticEngine.AddToAlbum(_db, SelectedAlbum.Album.Id, CurrentImageId));
        StatusText = $"已将图片添加到'{SelectedAlbum.Album.Name}'";
        _changed?.Invoke();
    }

    [RelayCommand]
    private async Task RemoveFromAlbumAsync()
    {
        if (SelectedAlbum is null || CurrentImageId <= 0)
        {
            StatusText = "请先选择相册和图片";
            return;
        }

        await UiWork.RunDatabaseAsync(() => SemanticEngine.RemoveFromAlbum(_db, SelectedAlbum.Album.Id, CurrentImageId));
        StatusText = $"已从'{SelectedAlbum.Album.Name}'移除图片";
        _changed?.Invoke();
    }

    [RelayCommand]
    private async Task AutoCreateTimeLineAlbumsAsync()
    {
        IsBusy = true;
        try
        {
            var albums = await UiWork.RunDatabaseAsync(() => SemanticEngine.AutoCreateTimeLineAlbums(_db));
            var refreshed = await UiWork.ReadSnapshotAsync("Semantic.Albums", _db, reader => SemanticEngine.GetAlbums(reader).ToArray());
            UpdateAlbums(refreshed);
            StatusText = $"时间线相册已增量更新；新建 {albums.Count} 个，其余仅补充新增照片";
            _changed?.Invoke();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AutoCreateCameraAlbumsAsync()
    {
        IsBusy = true;
        try
        {
            var albums = await UiWork.RunDatabaseAsync(() => SemanticEngine.AutoCreateCameraAlbums(_db, autoTag: true));
            var snapshot = await UiWork.ReadSnapshotAsync("Semantic.Catalog", _db, reader => (Albums: SemanticEngine.GetAlbums(reader).ToArray(), Tags: SemanticEngine.GetTags(reader).ToArray()));
            UpdateAlbums(snapshot.Albums);
            UpdateTags(snapshot.Tags);
            StatusText = $"相机相册已增量更新；新建 {albums.Count} 个，其余仅补充新增照片和标签";
            _changed?.Invoke();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AcceptSuggestionAsync(long imageId, string tagName)
    {
        if (!await CommitCatalogAsync(new("create-tag-album", tagName, [imageId]),
            () => SemanticEngine.AddTagWithAlbum(_db, tagName, [imageId]))) return;

        StatusText = $"已接受建议并标记: {tagName}";
        RemoveSuggestion(imageId, tagName);
        _changed?.Invoke();
    }

    private async Task<bool> CommitCatalogAsync(ManualCatalogChange change, Action saveLocally)
    {
        if (_services.ServiceMode && _services.SyncClient is { UsesAccountSpace: true } sync)
        {
            try
            {
                StatusText = "正在提交标签和相册…";
                await sync.ApplyManualCatalogChangeAsync(_db, change);
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                AppServices.QueueRemoteMirrorReconciliation("remote mirror sync failed");
                StatusText = "标签和相册尚未确认，请刷新查看提交状态";
                return false;
            }
        }
        else await UiWork.RunDatabaseAsync("Semantic.SaveCatalog", saveLocally);
        var snapshot = await UiWork.ReadSnapshotAsync("Semantic.SaveCatalog.Readback", _db,
            reader => (Tags: SemanticEngine.GetTags(reader).ToArray(), Albums: SemanticEngine.GetAlbums(reader).ToArray()));
        UpdateTags(snapshot.Tags);
        UpdateAlbums(snapshot.Albums);
        return true;
    }

    private async Task RejectSuggestionAsync(long imageId, string tagName)
    {
        await UiWork.RunDatabaseAsync(() => SemanticEngine.RejectSuggestion(_db, imageId, tagName));
        RemoveSuggestion(imageId, tagName);
        StatusText = $"已拒绝建议：{tagName}，不会再次自动出现";
    }

    private void RemoveSuggestion(long imageId, string tagName)
    {
        if (CurrentImageId == imageId && Suggestions.FirstOrDefault(item => item.TagName == tagName) is { } suggestion)
            Suggestions.Remove(suggestion);
    }
}

// Supporting ViewModel classes
public partial class TagItemViewModel : ObservableObject
{
    public Tag Tag { get; }
    
    [ObservableProperty]
    private int _albumCount; // Images count

    public TagItemViewModel(Tag tag)
    {
        Tag = tag;
    }
}

public partial class AlbumItemViewModel : ObservableObject
{
    public Album Album { get; }
    
    [ObservableProperty]
    private int _imageCount;

    public AlbumItemViewModel(Album album)
    {
        Album = album;
    }
    
    public void UpdateImageCount(int count)
    {
        ImageCount = count;
    }
}

public partial class SuggestedTagVM : ObservableObject
{
    public SuggestedTag SuggestedTag { get; }
    
    public string TagName => SuggestedTag.TagName;
    public Confidence Confidence => SuggestedTag.Confidence;
    public string ConfidenceLabel => Confidence switch
    {
        Confidence.High => "高置信度",
        Confidence.Medium => "中等",
        _ => "低置信度"
    };

    [RelayCommand]
    private async Task AcceptAsync()
    {
        if (OnAccept != null && !string.IsNullOrEmpty(TagName))
            await OnAccept(TagName);
    }

    public Func<string, Task>? OnAccept { get; set; }
    public Func<string, Task>? OnReject { get; set; }

    [RelayCommand]
    private async Task RejectAsync()
    {
        if (OnReject is not null) await OnReject(TagName);
    }
    
    public SuggestedTagVM(SuggestedTag suggestedTag)
    {
        SuggestedTag = suggestedTag;
    }
}
