namespace Picer.Core.Gateway;

public enum VideoPlaybackMode { Automatic, PreferStreaming, Download }
public enum VideoPlayerKind { Unknown, Vlc, Mpv }
public static class VideoPlayerPolicy
{
    public const int DefaultStreamingBufferSeconds = 3;

    public static int NormalizeStreamingBuffer(int seconds) => seconds == 5 ? 5 : DefaultStreamingBufferSeconds;

    public static IEnumerable<string> StreamingBufferArguments(VideoPlayerKind player, int seconds)
    {
        var duration = NormalizeStreamingBuffer(seconds);
        var value = duration.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return player switch
        {
            VideoPlayerKind.Vlc => ["--network-caching=" + value + "000"],
            VideoPlayerKind.Mpv => ["--cache=yes", "--cache-pause=yes", "--cache-pause-initial=yes",
                "--cache-pause-wait=" + value, "--cache-secs=" + value],
            _ => []
        };
    }

    public static VideoPlayerKind Identify(string executable, string? productName)
    {
        var name = Path.GetFileNameWithoutExtension(executable);
        if (name.Equals("vlc", StringComparison.OrdinalIgnoreCase) && productName?.Contains("VLC", StringComparison.OrdinalIgnoreCase) == true) return VideoPlayerKind.Vlc;
        if (name.Equals("mpv", StringComparison.OrdinalIgnoreCase) && productName?.Contains("mpv", StringComparison.OrdinalIgnoreCase) == true) return VideoPlayerKind.Mpv;
        return VideoPlayerKind.Unknown;
    }
    public static bool ShouldStream(VideoPlaybackMode mode, VideoPlayerKind player, bool serviceSupportsStreaming, bool hasExecutable) =>
        serviceSupportsStreaming && hasExecutable && mode != VideoPlaybackMode.Download && (mode == VideoPlaybackMode.PreferStreaming || player != VideoPlayerKind.Unknown);
}
