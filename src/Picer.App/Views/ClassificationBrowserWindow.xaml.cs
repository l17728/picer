using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Picer.Core.Classification;
using Picer.Core.Gateway;
using Picer.Core.Models;
using Picer.App.ViewModels;

namespace Picer.App.Views;

public partial class ClassificationBrowserWindow : Window
{
    internal Func<Task>? RefreshConfirmedAlbums { get; init; }
    private readonly ClassificationV2Client _client;
    private readonly CancellationTokenSource _closed = new();
    private ClassificationTaxonomySnapshot? _taxonomy;
    private ClassificationBrowseResult? _browse;
    private ClassificationBrowseResult? _treeBrowse;
    private ClassificationV2Client.UserTagCatalog? _userTags;
    private const string UserTagsRoot = "nav.user_tags";
    private string? _selectedTreeKey;
    private string? _selectedLabelId;
    private IReadOnlyList<string> _selectedFilterIds = Array.Empty<string>();
    private readonly ObservableCollection<PhotoRow> _rows = new();
    private long _browseVersion;
    private bool _needsTreeRebuild;
    private bool _refreshing;
    private bool _loadingMore;
    private bool _restoringSelection;
    private ClassificationJob? _job;
    private bool _retrying;

    public ClassificationBrowserWindow() : this(new ClassificationV2Client()) { }

    internal ClassificationBrowserWindow(ClassificationV2Client client)
    {
        _client = client;
        InitializeComponent();
        Loaded += async (_, _) => await Task.WhenAll(RefreshAsync(), RefreshJobAsync());
        Closed += (_, _) => { _closed.Cancel(); _client.Dispose(); _closed.Dispose(); };
    }

    // rebuildTree: the taxonomy and the per-label counts do not depend on which node is selected,
    // so selecting a node only reloads the photo list. The tree is rebuilt only when its nodes or
    // counts can have changed (first load, filter toggles, refresh, decisions, scan).
    internal async Task RefreshAsync(bool rebuildTree = true)
    {
        var version = ++_browseVersion;
        _needsTreeRebuild |= rebuildTree;
        _refreshing = true;
        _loadingMore = false;
        SetDecisionButtons(false);
        try
        {
            if (_needsTreeRebuild)
            {
                var tagCatalog = await _client.ReadUserTags(_closed.Token);
                if (version != _browseVersion || _closed.IsCancellationRequested) return;
                _userTags = tagCatalog;
                // Remove a deleted catalog selection before using its former label ID in a query.
                if (IsUserTagSelected)
                {
                    _needsTreeRebuild = false;
                    BuildLabelTree();
                }
            }
            var page = await BrowsePage(null);
            if (version != _browseVersion || _closed.IsCancellationRequested) return;
            if (!IsUserTagSelected) _treeBrowse = page;
            _browse = page;
            _taxonomy = page.Taxonomy;
            if (_needsTreeRebuild)
            {
                _needsTreeRebuild = false;
                if (BuildLabelTree())
                {
                    page = await BrowsePage(null);
                    if (version != _browseVersion || _closed.IsCancellationRequested) return;
                    _browse = page;
                    _taxonomy = page.Taxonomy;
                }
            }
            _rows.Clear();
            foreach (var photo in _browse.Photos) _rows.Add(new PhotoRow(photo, _taxonomy, _closed.Token));
            Photos.ItemsSource = _rows;
            UpdateStatus();
            SetDecisionButtons(!IsUserTagSelected && !string.IsNullOrEmpty(_browse.Epoch)
                && _taxonomy.Definitions.Any(definition => definition.LabelId == _selectedLabelId));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (version == _browseVersion) { _browse = null; Feedback.Text = "分类读取失败：" + ex.Message; }
        }
        finally { if (version == _browseVersion) _refreshing = false; }
    }

    private Task<ClassificationBrowseResult> BrowsePage(string? cursor)
    {
        var filter = new ClassificationFilter(
            _selectedFilterIds.Count == 0
                ? Array.Empty<ClassificationFilterGroup>()
                : new[] { new ClassificationFilterGroup(ClassificationMatchMode.Any, _selectedFilterIds) },
            Array.Empty<string>());
        var request = new ClassificationBrowseRequest(filter,
            IncludeSuggestions.IsChecked == true, IncludeLegacy.IsChecked == true, Cursor: cursor);
        return IsUserTagSelected ? _client.BrowseUserTags(request, _closed.Token) : _client.Browse(request, _closed.Token);
    }

    private bool IsUserTagSelected => _selectedTreeKey is { } key && (key == UserTagsRoot || IsUserTag(key));
    private static bool IsUserTag(string id) => id.StartsWith("user.tag.", StringComparison.Ordinal);

    private void UpdateStatus()
    {
        if (_browse is null || _taxonomy is null) return;
        var selection = (LabelTree.SelectedItem as TreeViewItem)?.Tag as TreeNodeSelection;
        var name = selection?.Key == UserTagsRoot ? "用户标签"
            : selection is not null && IsUserTag(selection.Key) ? _userTags?.Tags.FirstOrDefault(tag => tag.Id == selection.Key)?.Name ?? "用户标签"
            : _selectedLabelId is null ? "全部分类" : _taxonomy.Labels.FirstOrDefault(x => x.Id == _selectedLabelId)?.Name ?? _selectedLabelId;
        StatusText.Text = $"{name}：已加载 {_rows.Count} / {_browse.Matched} 张照片" + (_browse.NextCursor is null ? "" : "（继续滚动自动加载）");
    }

    internal async Task LoadMoreAsync()
    {
        if (_refreshing || _loadingMore || _browse?.NextCursor is null) return;
        var version = _browseVersion;
        _loadingMore = true;
        try
        {
            var page = await BrowsePage(_browse.NextCursor);
            if (version != _browseVersion || _closed.IsCancellationRequested) return;
            _browse = page;
            foreach (var photo in page.Photos) _rows.Add(new PhotoRow(photo, _taxonomy ?? page.Taxonomy, _closed.Token));
            UpdateStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (version == _browseVersion) Feedback.Text = "继续加载失败：" + ex.Message; }
        finally { if (version == _browseVersion) _loadingMore = false; }
    }

    private bool BuildLabelTree()
    {
        var taxonomy = _treeBrowse?.Taxonomy;
        if (taxonomy is null) return false;
        // A rebuild must never undo what the user did to the tree: remember which nodes were
        // expanded or collapsed and which one was selected, then put that state back.
        var wasExpanded = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in TreeNodes())
            if (item.Tag is TreeNodeSelection selection) wasExpanded[selection.Key] = item.IsExpanded;
        var selectedKey = LabelTree.SelectedItem is TreeViewItem { Tag: TreeNodeSelection selectedTag } ? selectedTag.Key : null;
        LabelTree.Items.Clear();
        var counts = _treeBrowse?.Counts;
        var graph = new ClassificationTaxonomy(taxonomy.Labels, taxonomy.Edges);
        var labels = taxonomy.Labels.Where(label => label.Active && label.Id != UserTagsRoot && !IsUserTag(label.Id))
            .ToDictionary(label => label.Id, StringComparer.Ordinal);
        var children = labels.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        var parents = labels.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var edge in taxonomy.Edges.Where(edge => edge.Kind != TaxonomyEdgeKind.Related))
        {
            if (!labels.ContainsKey(edge.ParentId) || !labels.ContainsKey(edge.ChildId)) continue;
            children[edge.ParentId].Add(edge.ChildId);
            parents[edge.ChildId].Add(edge.ParentId);
        }
        bool HasPhotos(string id) => counts is null || counts.GetValueOrDefault(id) > 0;
        var published = labels.Keys.Where(id => id.StartsWith("dynamic.", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var ancestorsOfPublishedLabels = new Queue<string>(published);
        while (ancestorsOfPublishedLabels.TryDequeue(out var publishedId))
            foreach (var parent in parents[publishedId])
                if (published.Add(parent)) ancestorsOfPublishedLabels.Enqueue(parent);
        bool Visible(string id) => HasPhotos(id) || published.Contains(id);
        string[] MatchingIds(string id) => graph.Expand(id).Where(child => graph.Labels.TryGetValue(child, out var label) && label is { Assignable: true, Active: true })
            .Order(StringComparer.Ordinal).ToArray();
        var roots = new List<TreeViewItem>();
        foreach (var group in labels.Values.GroupBy(label => label.Dimension).OrderBy(group => group.Key))
        {
            var navigationRootId = "nav." + group.Key;
            var hasNavigationRoot = labels.ContainsKey(navigationRootId);
            var groupIds = hasNavigationRoot
                ? MatchingIds(navigationRootId).Where(Visible).ToArray()
                : group.Where(label => label.Assignable && Visible(label.Id)).Select(label => label.Id)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var dimensionCount = hasNavigationRoot
                ? counts?.GetValueOrDefault(navigationRootId) ?? 0
                : counts?.GetValueOrDefault(ClassificationCountKeys.Dimension(group.Key)) ?? 0;
            if (groupIds.Length == 0) continue;
            var root = new TreeViewItem
            {
                Header = $"{DimensionName(group.Key)}（{dimensionCount}）", IsExpanded = true,
                Tag = new TreeNodeSelection("dimension:" + group.Key, groupIds, null)
            };
            // The preset's nav.<dimension> root defines the smart-album tree. Cross-dimension
            // Browse edges intentionally make a place (for example a park) visible under both
            // Place and Outdoor; each node's count is the distinct photo union of its subtree.
            if (hasNavigationRoot && Visible(navigationRootId))
                root.Items.Add(CreateNode(labels[navigationRootId], new HashSet<string>(StringComparer.Ordinal)));
            else
            {
                var rootsInDimension = group.Where(label => Visible(label.Id)
                    && !parents[label.Id].Any(parent => labels.TryGetValue(parent, out var parentLabel)
                        && parentLabel.Dimension == group.Key && Visible(parent)))
                    .OrderBy(label => label.Name, StringComparer.Ordinal).ThenBy(label => label.Id, StringComparer.Ordinal);
                foreach (var label in rootsInDimension) root.Items.Add(CreateNode(label, new HashSet<string>(StringComparer.Ordinal)));
            }
            roots.Add(root);
        }
        if (_userTags is { Tags.Count: > 0 } catalog)
        {
            var root = new TreeViewItem
            {
                Header = $"用户标签（{catalog.PhotoCount}）", IsExpanded = true,
                Tag = new TreeNodeSelection(UserTagsRoot, catalog.Tags.Select(tag => tag.Id).ToArray(), null)
            };
            foreach (var tag in catalog.Tags)
                root.Items.Add(new TreeViewItem
                {
                    Header = $"{tag.Name}（{tag.Count}）",
                    Tag = new TreeNodeSelection(tag.Id, [tag.Id], null)
                });
            LabelTree.Items.Add(root);
        }
        foreach (var root in roots) LabelTree.Items.Add(root);
        foreach (var item in TreeNodes())
            if (item.Tag is TreeNodeSelection selection && wasExpanded.TryGetValue(selection.Key, out var expanded)) item.IsExpanded = expanded;
        var filterChanged = false;
        if (selectedKey is not null)
        {
            var selected = TreeNodes().FirstOrDefault(item => item.Tag is TreeNodeSelection selection && selection.Key == selectedKey);
            if (selected?.Tag is TreeNodeSelection restored)
            {
                filterChanged = !_selectedFilterIds.SequenceEqual(restored.FilterIds, StringComparer.Ordinal);
                _selectedFilterIds = restored.FilterIds;
                _selectedLabelId = restored.DecisionLabelId;
                _selectedTreeKey = restored.Key;
                // Re-selecting raises SelectedItemChanged; the photo list is reloaded right after this.
                _restoringSelection = true;
                try { selected.IsSelected = true; }
                finally { _restoringSelection = false; }
            }
            else
            {
                _selectedLabelId = null;
                _selectedTreeKey = null;
                _selectedFilterIds = Array.Empty<string>();
                filterChanged = true;
            }
        }
        return filterChanged;

        TreeViewItem CreateNode(ClassificationLabel label, HashSet<string> ancestors)
        {
            if (!ancestors.Add(label.Id)) return new TreeViewItem { Header = $"{label.Name}（{counts?.GetValueOrDefault(label.Id) ?? 0}）" };
            var matchingIds = MatchingIds(label.Id);
            var node = new TreeViewItem
            {
                Header = $"{label.Name}（{counts?.GetValueOrDefault(label.Id) ?? 0}）",
                Tag = new TreeNodeSelection(label.Id, matchingIds,
                    label.Assignable && !label.Id.StartsWith("user.tag.", StringComparison.Ordinal) ? label.Id : null)
            };
            foreach (var child in children[label.Id].Distinct(StringComparer.Ordinal)
                .Where(child => labels.TryGetValue(child, out var childLabel) && Visible(childLabel.Id))
                .Select(child => labels[child]).OrderBy(child => child.Name, StringComparer.Ordinal).ThenBy(child => child.Id, StringComparer.Ordinal))
                node.Items.Add(CreateNode(child, new HashSet<string>(ancestors, StringComparer.Ordinal)));
            return node;
        }
    }

    private static string DimensionName(string dimension) => dimension switch
    {
        "subject" => "人物与主体", "nature" => "自然与风景", "place" => "地点与空间",
        "architecture" => "城市与建筑", "activity" => "活动", "event" => "事件与节日",
        "object" => "物品与食物", "environment" => "环境与光线", "document" => "文档资料",
        _ => dimension
    };

    private void SetDecisionButtons(bool enabled)
    {
        ConfirmClassificationButton.IsEnabled = enabled;
        RejectClassificationButton.IsEnabled = enabled;
    }

    private IEnumerable<TreeViewItem> TreeNodes() => LabelTree.Items.OfType<TreeViewItem>().SelectMany(SelfAndDescendants);
    private static IEnumerable<TreeViewItem> SelfAndDescendants(TreeViewItem node)
    {
        yield return node;
        foreach (var child in node.Items.OfType<TreeViewItem>())
            foreach (var descendant in SelfAndDescendants(child)) yield return descendant;
    }

    private async void LabelTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_restoringSelection) return;
        if (e.NewValue is TreeViewItem { Tag: TreeNodeSelection selection })
        {
            _selectedFilterIds = selection.FilterIds;
            _selectedLabelId = selection.DecisionLabelId;
            _selectedTreeKey = selection.Key;
            // Selecting a node only changes which photos are listed; the tree stays exactly as it is.
            await RefreshAsync(rebuildTree: false);
        }
    }
    private async void FilterChanged(object sender, RoutedEventArgs e) { if (IsLoaded) await RefreshAsync(); }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Task.WhenAll(RefreshAsync(), RefreshJobAsync());
    private async Task RefreshJobAsync()
    {
        try { ShowJob(await _client.Latest(_closed.Token)); }
        catch (Exception ex) { ShowJob(null); JobStatus.Text = "任务状态读取失败：" + ex.Message; }
    }
    private void ShowJob(ClassificationJob? job)
    {
        _job = job;
        var calls = job is null ? "" : job.MaximumCalls == 0 ? $"{job.UsedCalls}（不限）" : $"{job.UsedCalls}/{job.MaximumCalls}";
        JobStatus.Text = job is null ? "暂无分类任务" : $"最近任务：成功 {job.Succeeded}，失败或已过期 {job.Failed}，排队 {job.Pending}，处理中 {job.Running}，已用调用 {calls}";
        RetryFailed.IsEnabled = !_retrying && job is { Failed: > 0, State: "running" or "queued" or "partial_failed" }
            && (job.MaximumCalls == 0 || job.UsedCalls < job.MaximumCalls);
    }
    private async void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        if (_retrying || _job is not { } job) return;
        _retrying = true;
        RetryFailed.IsEnabled = false;
        try
        {
            var updated = await _client.Control(job.Id, "retry-failed", _closed.Token);
            ShowJob(updated);
            Feedback.Text = "已检查本任务失败项，请刷新查看处理进度。";
        }
        catch (Exception ex) { Feedback.Text = "重试失败：" + ex.Message; }
        finally { _retrying = false; await RefreshJobAsync(); }
    }
    private async void LoadMore_Click(object sender, RoutedEventArgs e) => await LoadMoreAsync();
    private async void Photos_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 3) await LoadMoreAsync();
    }
    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        try { var plan = await _client.Plan(_closed.Token); Feedback.Text = $"扫描计划：待处理 {plan.Pending}，未变化 {plan.Unchanged}"; await RefreshAsync(); }
        catch (Exception ex) { Feedback.Text = "扫描失败：" + ex.Message; }
    }
    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        try { var plan = await _client.Plan(_closed.Token); var job = await _client.Start(plan.Id, _closed.Token); ShowJob(job); Feedback.Text = $"分类任务已启动：{job.Total} 张照片"; }
        catch (Exception ex) { Feedback.Text = "启动失败：" + ex.Message; }
    }
    private async void Suggestions_Click(object sender, RoutedEventArgs e)
    {
        var token = _closed.Token;
        try
        {
            var snapshot = await BrowsePage(null);
            var dialog = new ClassificationSuggestionsWindow(_client, snapshot.Taxonomy, await _client.Proposals(token)) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            await RefreshAsync();
            if (dialog.MatchJob is { } job)
            {
                var seen = 0;
                Feedback.Text = $"已接受新标签，正在匹配 {job.Total} 张代表照片。";
                while (job.State is "queued" or "running")
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                    job = await _client.Job(job.Id, token);
                    if (job.State is ("queued" or "running") && job.Succeeded > seen) { seen = job.Succeeded; await RefreshAsync(); }
                }
                await RefreshAsync();
                Feedback.Text = $"代表照片匹配：完成 {job.Succeeded}，失败或过期 {job.Failed}，待处理 {job.Pending}。";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Feedback.Text = "新标签建议：" + ex.Message; }
    }
    private void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var row in Photos.Items.OfType<PhotoRow>()) row.Selected = true; }
    private void ClearSelection_Click(object sender, RoutedEventArgs e) { foreach (var row in Photos.Items.OfType<PhotoRow>()) row.Selected = false; }
    private async void Decision_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _browse?.Epoch is not { Length: > 0 } epoch || _selectedLabelId is null) { Feedback.Text = "请先选择左侧分类和照片。"; return; }
        var selected = Photos.Items.OfType<PhotoRow>().Where(x => x.Selected).ToArray();
        if (selected.Length == 0) { Feedback.Text = "请先勾选照片。"; return; }
        try
        {
            var decision = new ClassificationDecision(Guid.NewGuid().ToString("N"), epoch, _selectedLabelId,
                button.Tag?.ToString() ?? "confirm", selected.ToDictionary(x => x.Record.ImageId, x => x.Record.ContentIdentity),
                selected.ToDictionary(x => x.Record.ImageId, x => x.Record.OwnerId), _browse.Taxonomy.Revision,
                selected.ToDictionary(x => x.Record.ImageId, x => x.Record.ManualFingerprint
                    ?? throw new InvalidOperationException("照片缺少人工审核版本，请刷新后重试。")));
            var applied = await _client.Decide(decision, _closed.Token);
            if (applied > 0 && RefreshConfirmedAlbums is { } refreshAlbums)
                await refreshAlbums();
            await RefreshAsync();
            if (_browse is not null)
                Feedback.Text = applied > 0 ? $"已保存 {applied} 张照片的分类决定。" : "分类决定已保存在本机，等待同步。";
        }
        catch (Exception ex) { Feedback.Text = "提交失败：" + ex.Message; }
    }
    private async void Photos_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Photos.SelectedItem is not PhotoRow row) return;
        try
        {
            if (AppServices.ServiceMode && AppServices.Gateway is HttpIndexGateway remote)
                await Services.RemotePhotoPreview.OpenAsync(remote, row.Record.ImageId, row.Record.Path, row.Preview.Record.Sha256);
            else if (File.Exists(row.Record.Path))
            {
                using var stream = File.OpenRead(row.Record.Path); var bitmap = new BitmapImage();
                bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze();
                new PhotoViewerWindow(bitmap, Path.GetFileName(row.Record.Path)) { Owner = this }.Show();
            }
        }
        catch (Exception ex) { Feedback.Text = "预览失败：" + ex.Message; }
    }

    internal static ImageRecord MediaRecord(ClassificationPhoto photo)
    {
        var identity = photo.ContentIdentity;
        var digest = identity.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? identity[7..] : identity;
        var sha256 = digest.Length == 64 && digest.All(Uri.IsHexDigit) ? digest : null;
        return new ImageRecord
        {
            Id = photo.ImageId, Path = photo.Path, ThumbPath = photo.ThumbnailPath, Sha256 = sha256,
            // Keep the versioned thumbnail key for local identities without presenting it as an original file hash.
            ContentSha256 = sha256 ?? identity
        };
    }

    private sealed class PhotoRow : ObservableObject
    {
        public ClassificationPhoto Record { get; }
        private bool _selected;
        public bool Selected { get => _selected; set => SetProperty(ref _selected, value); }
        public string Name => Path.GetFileName(Record.Path);
        public string Labels { get; }
        public ImageItemViewModel Preview { get; }
        public PhotoRow(ClassificationPhoto photo, ClassificationTaxonomySnapshot taxonomy, CancellationToken token)
        {
            Record = photo; Labels = string.Join("、", photo.LabelIds.Select(id => taxonomy.Labels.FirstOrDefault(x => x.Id == id)?.Name ?? id));
            Preview = new ImageItemViewModel(MediaRecord(photo), token, AppServices.GetClientServices());
        }
    }

    private sealed record TreeNodeSelection(string Key, string[] FilterIds, string? DecisionLabelId);
}
