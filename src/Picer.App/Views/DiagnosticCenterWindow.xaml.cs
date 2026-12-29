using System.Windows;
using Microsoft.Win32;
using System.Net.Http.Json;
using Picer.Core.Identity;

namespace Picer.App.Views;

public partial class DiagnosticCenterWindow : Window
{
    private readonly DiagnosticService _service;
    public DiagnosticCenterWindow(DiagnosticService service) { InitializeComponent(); _service = service; StatusText.Text = "正在后台统计缓存…"; Loaded += async (_, _) => { await RefreshCachesAsync(); await CheckRelayAsync(); }; }
    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true); try { var report = await _service.BuildReportAsync(new Progress<string>(x => StatusText.Text = x)); Components.ItemsSource = report.Components.Select(x => new ComponentRow(x.Name, x.Ready, x.State, FormatBytes(x.Bytes), x.License)).ToArray(); StatusText.Text = $"检查完成：数据库 v{report.DatabaseVersion}，完整性 {report.DatabaseIntegrity}；组件 {report.Components.Count(x => x.Ready)}/{report.Components.Count} 就绪。"; } catch (Exception ex) { StatusText.Text = $"健康检查失败：{ex.Message}"; } finally { SetBusy(false); }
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

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            using var client = AppServices.OpenDiagnosticClient();
            if (client is null) { StatusText.Text = "上报需登录照片空间。离线时可生成脱敏诊断包。"; return; }
            if (MessageBox.Show(this, $"向 {client.BaseAddress!.Authority} 上报版本、索引计数、完整性、缺失组件数量和最近最多 100 次缩略图失败的请求编号、媒体编号、状态码与耗时？不发送原始日志或照片。",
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

    private void SetBusy(bool busy) { UploadButton.IsEnabled = CheckButton.IsEnabled = !busy; Progress.IsIndeterminate = busy; }
    private string? Save(string filter, string name) { var dialog = new SaveFileDialog { Filter = filter, FileName = name, AddExtension = true }; return dialog.ShowDialog(this) == true ? dialog.FileName : null; }
    private static string FormatBytes(long bytes) { string[] units = ["B", "KB", "MB", "GB", "TB"]; var value = (double)bytes; var index = 0; while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; } return $"{value:F1} {units[index]}"; }
    private sealed record ComponentRow(string Name, bool Ready, string State, string SizeText, string License);
    private sealed record CacheRow(string Id, string Name, string Path, string SizeText, bool CanClear, string Note);
}
