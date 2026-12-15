using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Picer.App.Services;
using Picer.Core.Gateway;
using Picer.Core.Identity;

namespace Picer.App.Views;

public partial class RelayIndexBrowserWindow : Window
{
    private sealed record SourceChoice(long? Id, string Label);
    private sealed record MediaRow(long Id, string Path, string? Hash, bool IsVideo)
    {
        public string Name => System.IO.Path.GetFileName(Path);
    }

    private readonly DeviceAccountClient _account;
    private readonly CancellationTokenSource _closed = new();
    private HttpIndexGateway? _gateway;
    private string? _next;
    private bool _busy;
    private bool _openingMedia;
    private readonly bool _selectForMainWindow;
    internal HttpIndexGateway? SelectedGateway { get; private set; }

    public RelayIndexBrowserWindow(DeviceAccountClient account, bool selectForMainWindow = false)
    {
        _account = account;
        _selectForMainWindow = selectForMainWindow;
        InitializeComponent();
        if (selectForMainWindow) ConnectDevice.Content = "在主窗口打开";
        Loaded += async (_, _) => await RefreshDevicesAsync();
        Closing += (_, args) => args.Cancel = _openingMedia;
        Closed += (_, _) =>
        {
            _closed.Cancel();
            _gateway?.Dispose();
        };
    }

    private async void RefreshDevices_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();
    private async Task RefreshDevicesAsync() => await WhileBusyAsync(async () =>
    {
        var devices = await _account.ListRelayConnectorsAsync(_closed.Token);
        Devices.ItemsSource = devices;
        Devices.SelectedIndex = devices.Count > 0 ? 0 : -1;
        Status.Text = devices.Count > 0 ? "请选择索引设备并连接。" : "当前照片空间没有可用的 Relay 索引设备。";
    });

    private async void ConnectDevice_Click(object sender, RoutedEventArgs e)
    {
        if (Devices.SelectedItem is not RelayPeerIdentity device) return;
        await WhileBusyAsync(async () =>
        {
            var connected = await RelayIndexHttpHandler.ConnectAsync(_account, device.DeviceId, _closed.Token);
            try
            {
                var sources = await connected.ListSourcesAsync(_closed.Token);
                _closed.Token.ThrowIfCancellationRequested();
                if (_selectForMainWindow)
                {
                    SelectedGateway = connected;
                    DialogResult = true;
                    return;
                }
                _gateway?.Dispose();
                _gateway = connected;
                Sources.ItemsSource = new[] { new SourceChoice(null, "全部来源") }
                    .Concat(sources.Select(source => new SourceChoice(source.Id, source.Path))).ToArray();
                Sources.SelectedIndex = 0;
                _next = null;
                MediaRows.ItemsSource = null;
            }
            catch
            {
                if (!ReferenceEquals(_gateway, connected) && !ReferenceEquals(SelectedGateway, connected)) connected.Dispose();
                throw;
            }
            await LoadPageAsync(null);
        });
    }

    private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_gateway is not null && !_busy) await WhileBusyAsync(() => LoadPageAsync(null));
    }

    private async void FirstPage_Click(object sender, RoutedEventArgs e) => await WhileBusyAsync(() => LoadPageAsync(null));
    private async void NextPage_Click(object sender, RoutedEventArgs e)
    {
        if (_next is { } cursor) await WhileBusyAsync(() => LoadPageAsync(cursor));
    }

    private async Task LoadPageAsync(string? cursor)
    {
        if (_gateway is not { } gateway) return;
        var sourceId = (Sources.SelectedItem as SourceChoice)?.Id;
        _next = null;
        MediaRows.ItemsSource = null;
        MediaRow[] rows;
        int total;
        if (MediaType.SelectedIndex == 1)
        {
            var page = await gateway.ListVideosAsync(sourceId, 100, cursor, _closed.Token);
            rows = page.Items.Select(video => new MediaRow(video.Id, video.Path, video.Sha256, true)).ToArray();
            _next = page.NextCursor;
            total = page.TotalCount;
        }
        else
        {
            var page = await gateway.ListImagesAsync(sourceId, pageSize: 100, cursor: cursor, cancellationToken: _closed.Token);
            rows = page.Items.Select(image => new MediaRow(image.Id, image.Path, image.ContentSha256 ?? image.Sha256, false)).ToArray();
            _next = page.NextCursor;
            total = page.TotalCount;
        }
        MediaRows.ItemsSource = rows;
        Status.Text = $"本页 {rows.Length} 项，共 {total} 项";
    }

    private async void MediaRows_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(MediaRows, source) is DataGridRow)
            await OpenSelectedAsync();
    }

    private async void OpenMedia_Click(object sender, RoutedEventArgs e) => await OpenSelectedAsync();
    private Task OpenSelectedAsync() => WhileBusyAsync(async () =>
    {
        if (_gateway is not { } gateway || MediaRows.SelectedItem is not MediaRow row) return;
        _openingMedia = true;
        try { await MediaPlayback.OpenAsync(gateway, row.Id, row.IsVideo, row.Path, row.Hash); }
        finally { _openingMedia = false; }
    });

    private async Task WhileBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateControls();
        try { await action(); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            Status.Text = "当前照片空间未开放 Relay 数据连接，或所选设备已离线。";
        }
        catch (Exception exception)
        {
            Status.Text = $"读取设备索引失败，请检查连接后重试（{exception.GetType().Name}）。";
        }
        finally
        {
            _busy = false;
            if (!_closed.IsCancellationRequested) UpdateControls();
        }
    }

    private void Devices_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();
    private void MediaRows_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();
    private void UpdateControls()
    {
        if (!IsLoaded) return;
        RefreshDevices.IsEnabled = Devices.IsEnabled = !_busy;
        ConnectDevice.IsEnabled = !_busy && Devices.SelectedItem is not null;
        Sources.IsEnabled = MediaType.IsEnabled = FirstPage.IsEnabled = !_busy && _gateway is not null;
        NextPage.IsEnabled = !_busy && _next is not null;
        OpenMedia.IsEnabled = !_busy && MediaRows.SelectedItem is not null;
    }
}
