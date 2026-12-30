using System.Windows;
using Microsoft.Win32;
using System.Net.Http.Json;
using Picer.Core.Identity;

namespace Picer.App.Views;

public partial class DiagnosticCenterWindow : Window
{
    private readonly DiagnosticService _service;
    public DiagnosticCenterWindow(DiagnosticService service)
    {
        InitializeComponent();
        _service = service;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool active = false;
        timer.Tick += async (_, _) =>
        {
            var progress = AppServices.CurrentMirrorProgress;
            LiveMirrorText.Text = progress?.Describe(Environment.TickCount64) ?? "当前没有正在运行的索引同步";
            var finished = active && progress is null;
            active = progress is not null;
            if (finished) await RefreshMirrorAsync();
        };
        if (AppServices.ServiceMode) timer.Start();
        Closed += (_, _) => timer.Stop();
        StatusText.Text = "正在后台统计缓存…"; Loaded += async (_, _) => { MirrorPanel.Visibility = AppServices.ServiceMode ? Visibility.Visible : Visibility.Collapsed; await RefreshMirrorAsync(); await RefreshCachesAsync(); await CheckRelayAsync(); }; }
    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true); try { var report = await _service.BuildReportAsync(new Progress<string>(x => StatusText.Text = x)); if (report.Mirror is { } mirror) MirrorText.Text = DescribeMirror(mirror); Components.ItemsSource = report.Components.Select(x => new ComponentRow(x.Name, x.Ready, x.State, FormatBytes(x.Bytes), x.License)).ToArray(); StatusText.Text = $"检查完成：数据库 v{report.DatabaseVersion}，完整性 {report.DatabaseIntegrity}；组件 {report.Components.Count(x => x.Ready)}/{report.Components.Count} 就绪。"; } catch (Exception ex) { StatusText.Text = $"健康检查失败：{ex.Message}"; } finally { SetBusy(false); }
    }
    private async void ProbeServices_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true); try { var results = await _service.ProbeModelServicesAsync(); ServiceStatus.Text = string.Join(Environment.NewLine, results.Select(x => $"{x.Name}：{(x.Reachable ? "可达" : "不可达")} / {(x.Secure ? "HTTPS" : "不安全")} / {x.LatencyMs} ms / {x.Detail}")); StatusText.Text = "模型服务探测完成"; } catch (Exception ex) { ServiceStatus.Text = $"探测失败：{ex.Message}"; } finally { SetBusy(false); }
    }
    private async void Json_Click(object sender, RoutedEventArgs e) { var path = Save("JSON 报告|*.json", "picer-diagnostic.json"); if (path is null) return; SetBusy(true); try { await _service.ExportJsonAsync(path); StatusText.Text = $"JSON 报告已导出：{path}"; } catch (Exception ex) { StatusText.Text = ex.Message; } finally { SetBusy(false); } }
    private async void Csv_Click(object sender, RoutedEventArgs e) { var path = Save("CSV 报告|*.csv", "picer-diagnostic.csv"); if (path is null) return; SetBusy(true); try { await _service.ExportCsvAsync(path); StatusText.Text = $"CSV 报告已导出：{path}"; } catch (Exception ex) { StatusText.Text = ex.Message; } finally { SetBusy(false); } }
    private async void Package_Click(object sender, RoutedEventArgs e) { var path = Save("诊断包|*.zip", "picer-diagnostic-redacted.zip"); if (path is null) return; SetBusy(true); try { await _service.CreateDiagnosticPackageAsync(path); StatusText.Text = $"脱敏诊断包已生成：{path}"; } catch (Exception ex) { StatusText.Text = ex.Message; } finally { SetBusy(false); } }
    private async void RefreshCaches_Click(object sender, RoutedEventArgs e) => await RefreshCachesAsync();
    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        if (Caches.SelectedItem is not CacheRow row || !row.CanClear) { StatusText.Text = "请选择允许清理的缓存区域。"; return; }
        if (MessageBox.Show($"确认清理“{row.Name}”？这些文件可重新生成，但首次重新访问会变慢。", "确认清理缓存", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { await Task.Run(() => _service.ClearCache(row.Id)); await RefreshCachesAsync(); StatusText.Text = $"已清理：{row.Name}。"; } catch (Exception ex) { StatusText.Text = $"清理失败：{ex.Message}"; }
    }
    private async Task RefreshCachesAsync() { Caches.ItemsSource = await Task.Run(() => _service.GetCaches().Select(x => new CacheRow(x.Id, x.Name, x.Path, FormatBytes(x.Bytes), x.CanClear, x.Note)).ToArray()); }
    private async Task CheckRelayAsync()
    {
        try
        {
            using var client = AppServices.OpenDiagnosticClient();
            if (client is null) { StatusText.Text = "未连接照片空间。"; return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var peers = await client.GetFromJsonAsync<RelayPeerIdentity[]>("api/index/v1/peers", timeout.Token);
            ServiceStatus.Text = peers is { Length: > 0 } ? "本地索引中继在线" :
                "未发现在线的本地索引中继。使用本地索引时请检查连接。云端缩略图需另查媒体代理。";
        }
        catch (Exception) { ServiceStatus.Text = "暂时无法查询索引中继状态。"; }
    }

    internal static string DescribeMirror(MirrorDiagnostic state)
    {
        static string When(DateTime? value) => value?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "暂无记录";
        var c = state.Counts;
        var lines = new List<string>
        {
            $"最近拉取 {When(state.LastPullUtc)}　最近同步完成 {When(state.LastSuccessUtc)}　连续未完成 {state.ConsecutiveFailures} 次" +
                (state.RetryPending ? "　等待重试" : ""),
            $"待处理 {c.Pending} 条（描述 {c.Descriptions}、相册关联 {c.AlbumLinks}、标签关联 {c.TagLinks}、人物等 {c.OtherEdits}、分类及目录操作 {c.FaceQueue}）" +
                (c.StagedFaces ? "　另有暂存人脸操作" : "") + (state.CanPublish ? "" : "　未启用账号编辑上传"),
            c.FaceAudit?.Summary ?? $"历史操作复核记录 {c.FaceReviews} 条",
            $"目录操作复核 {c.CatalogReviews}　元数据冲突 {c.Conflicts}　场景正文 {c.SceneTexts}　布局 {c.SceneLayouts}　成员不完整 {c.MissingSceneMembers}"
        };
        if (state.Catalog is { } check)
        {
            var status = !check.EpochMatches ? "索引代次不同，需重新同步" :
                check.RemoteMedia != c.MediaRevision || check.RemoteMetadata != c.MetadataRevision ? "版本有差异" : "版本相同";
            lines.Add($"核对于 {When(check.Utc)}　{status}　本地媒体/元数据 {c.MediaRevision}/{c.MetadataRevision}　云端 {check.RemoteMedia}/{check.RemoteMetadata}");
            if (check.EpochMatches && check.MissingAlbumLinks + check.MissingTagLinks > 0)
                lines.Add($"云端缺少关联目标（相册 {check.MissingAlbumLinks} 条，标签 {check.MissingTagLinks} 条）。保留本地修改，请核对原相册和标签。");
        }
        if (state.LastFailure is { } failure)
        {
            var reason = failure.Issue switch
            {
                MirrorIssue.MissingCatalog => "有待上传的关联在云端找不到相册或标签",
                MirrorIssue.PendingEdits => "仍有修改未确认，请核对云端索引",
                MirrorIssue.SnapshotExpired or MirrorIssue.SnapshotRequired => "读取快照失效",
                MirrorIssue.Dns => "域名解析失败",
                MirrorIssue.Tls => "安全连接失败",
                MirrorIssue.Connection or MirrorIssue.Timeout => "连接中断或超时",
                MirrorIssue.Conflict => "服务端冲突",
                MirrorIssue.Unauthorized => "授权失效或权限不足",
                MirrorIssue.DatabaseBusy => "数据库忙",
                MirrorIssue.Database => "数据库异常",
                _ => "同步未完成"
            };
            lines.Add($"上次异常 {When(failure.Utc)}　{reason}（{failure.Stage}/{failure.Issue}）" +
                (failure.HttpStatus > 0 ? $" HTTP {failure.HttpStatus}" : "") +
                (failure.SqliteCode > 0 ? $" SQLite {failure.SqliteCode}" : ""));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private async Task RefreshMirrorAsync()
    {
        try
        {
            var state = await Task.Run(AppServices.ReadMirrorDiagnostic);
            MirrorText.Text = state is null ? "" : DescribeMirror(state);
        }
        catch (Exception error) { MirrorText.Text = $"本地同步状态读取失败（{error.GetType().Name}）"; }
    }

    private async void Catalog_Click(object sender, RoutedEventArgs e) => await RunMirrorActionAsync(false);
    private async void Retry_Click(object sender, RoutedEventArgs e) => await RunMirrorActionAsync(true);

    private async Task RunMirrorActionAsync(bool retry)
    {
        SetBusy(true);
        StatusText.Text = retry ? "正在重试同步…" : "正在只读核对云端索引…";
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(retry ? 31 : 2));
            await AppServices.CheckMirrorCatalogAsync(deadline.Token);
            if (retry) await AppServices.SyncRemoteMirrorAsync(deadline.Token, requireMetadataSync: true);
            StatusText.Text = "已核对索引版本和关联目标，请查看待处理数量。";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "等待同步或核对超时，已保留本地修改，请查看同步阶段后再试。";
        }
        catch (Exception error)
        {
            var issue = MirrorFailure.From(error, MirrorStage.CatalogCheck, Guid.Empty, 0).Issue;
            StatusText.Text = $"操作未完成（{issue}），请检查连接和照片空间授权。";
        }
        finally { await RefreshMirrorAsync(); SetBusy(false); }
    }

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            using var client = AppServices.OpenDiagnosticClient();
            if (client is null) { StatusText.Text = "上报需登录照片空间。离线时可生成脱敏诊断包。"; return; }
            if (MessageBox.Show(this, $"向 {client.BaseAddress!.Authority} 上报版本、索引计数、完整性、同步时间和版本、待处理数量、最近一次失败的阶段和错误码、索引核对结果、缺失组件数量和最近最多 100 次缩略图失败的请求编号、媒体编号、状态码与耗时？不发送原始日志或照片。",
                "确认上报诊断信息", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            StatusText.Text = "正在生成诊断信息…";
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var report = await _service.BuildUploadAsync(deadline.Token);
            using var response = await client.PostAsJsonAsync("api/diagnostics/v1/gui", report, deadline.Token);
            response.EnsureSuccessStatusCode();
            var id = await response.Content.ReadFromJsonAsync<string>(deadline.Token);
            if (!Guid.TryParseExact(id, "N", out _)) throw new FormatException();
            StatusText.Text = $"上报成功，诊断编号 {id}";
        }
        catch (Exception ex) { StatusText.Text = $"上报失败（{ex.GetType().Name}），可生成脱敏诊断包。"; }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy) { CatalogButton.IsEnabled = RetryButton.IsEnabled = UploadButton.IsEnabled = CheckButton.IsEnabled = !busy; Progress.IsIndeterminate = busy; }
    private string? Save(string filter, string name) { var dialog = new SaveFileDialog { Filter = filter, FileName = name, AddExtension = true }; return dialog.ShowDialog(this) == true ? dialog.FileName : null; }
    private static string FormatBytes(long bytes) { string[] units = ["B", "KB", "MB", "GB", "TB"]; var value = (double)bytes; var index = 0; while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; } return $"{value:F1} {units[index]}"; }
    private sealed record ComponentRow(string Name, bool Ready, string State, string SizeText, string License);
    private sealed record CacheRow(string Id, string Name, string Path, string SizeText, bool CanClear, string Note);
}
