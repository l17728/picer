using System.Security.Cryptography;
using System.Text.Json;
using Picer.Core.Gateway;

namespace Picer.MediaAgent;

// The local service may publish its endpoint after the tray application starts.
internal sealed class LocalMediaConnection : IDisposable
{
    private readonly string _endpoint;
    private readonly string _root;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15000 };
    private AgentApplication? _local;
    private MediaAgentSettings? _settings;

    internal LocalMediaConnection(string endpoint, string root)
    {
        _endpoint = endpoint;
        _root = root;
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    internal string Status => _local?.ConnectionState == "Connected"
        ? "本地索引服务已连接，仅允许读取授权媒体。"
        : "本地索引服务未连接，请检查服务状态和目录授权。代理会自动重试。";

    internal void Refresh()
    {
        try
        {
            var next = AgentConfiguration.LoadRelaySource(_endpoint, _root);
            if (_settings is not null && _settings.ServiceUrl == next.ServiceUrl &&
                _settings.SpkiPin == next.SpkiPin && _settings.Token == next.Token &&
                _settings.Roots.SequenceEqual(next.Roots, StringComparer.OrdinalIgnoreCase)) return;
            Reset();
            _local = new AgentApplication(next);
            _settings = next;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
            CryptographicException or JsonException or UnauthorizedAccessException or FormatException)
        {
            if (_local is not null)
                Picer.Core.Logging.AppLogger.Warn("Local media connection suspended; type=" + ex.GetType().Name);
            Reset();
        }
    }

    private void Reset()
    {
        _local?.Dispose();
        _local = null;
        _settings = null;
    }

    public void Dispose()
    {
        _timer.Dispose();
        Reset();
    }
}
