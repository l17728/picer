using System.Text.Json;

namespace Picer.Core.Identity;

/// <summary>Method, gateway path and optional JSON body travel inside the authenticated ciphertext.</summary>
public sealed record RelayIndexQuery(string Method, string Path, JsonElement? Body = null)
{
    public static bool IsSupported(string method, string path) => method switch
    {
        "GET" => path is "health" or "api/gateway/v1/sources" or "api/gateway/v1/directories"
            or "api/gateway/v1/albums" or "api/gateway/v1/tags" or "api/gateway/v1/browser-metadata" or PeoplePath
            || TryPhoto(path, out _, out _) || TryVideoThumbnail(path, out _) || TryAsset(path, out _, out _) || TryRecord(path, out _, out _)
            || TryVideoDetails(path, out _, out _),
        "POST" => path is "api/gateway/v1/search" or "api/gateway/v1/video-search" or LeasePath,
        "HEAD" => TryAsset(path, out _, out _),
        _ => false
    };

    public const string LeasePath = "api/gateway/v1/media-lease";
    public const string PeoplePath = "api/gateway/v1/people";

    public static bool TryVideoDetails(string path, out long id, out string model)
    {
        const string prefix = "api/gateway/v1/videos/";
        const string suffix = "/details?model=";
        id = 0;
        model = "";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var separator = path.IndexOf(suffix, prefix.Length, StringComparison.Ordinal);
        if (separator <= prefix.Length || !long.TryParse(path.AsSpan(prefix.Length, separator - prefix.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id) || id <= 0)
            return false;
        var encoded = path[(separator + suffix.Length)..];
        if (encoded.Length is 0 or > 768) return false;
        model = Uri.UnescapeDataString(encoded);
        return model.Length is > 0 and <= 256 &&
            model.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '+');
    }
    public static bool TryAsset(string path, out long id, out bool video) =>
        TryMediaId(path, "api/gateway/v1/assets/images/", "api/gateway/v1/assets/videos/", out id, out video) && id > 0;

    public static bool TryRecord(string path, out long id, out bool video) =>
        TryMediaId(path, "api/gateway/v1/images/", "api/gateway/v1/videos/", out id, out video);

    public static bool TryVideoThumbnail(string path, out long id)
    {
        const string prefix = "api/gateway/v1/video-thumbs/";
        id = 0;
        return path.StartsWith(prefix, StringComparison.Ordinal) &&
            long.TryParse(path.AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private static bool TryMediaId(string path, string images, string videos, out long id, out bool video)
    {
        video = path.StartsWith(videos, StringComparison.Ordinal);
        id = 0;
        return (video || path.StartsWith(images, StringComparison.Ordinal)) && long.TryParse(path.AsSpan(video ? videos.Length : images.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id);
    }

    public static bool TryPhoto(string path, out long id, out bool preview)
    {
        const string thumbnails = "api/gateway/v1/thumbs/";
        const string previews = "api/gateway/v1/previews/";
        preview = path.StartsWith(previews, StringComparison.Ordinal);
        id = 0;
        if (!preview && !path.StartsWith(thumbnails, StringComparison.Ordinal)) return false;
        return long.TryParse(path.AsSpan(preview ? previews.Length : thumbnails.Length), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out id) && id > 0;
    }
}
