using System.Text.Json;
using Picer.Core.Identity;

namespace Picer.IndexService.Identity;

internal sealed class GuiDiagnosticInbox(string directory)
{
    private readonly object _gate = new();

    public async Task<IResult> ReceiveAsync(HttpContext context, string spaceId, string deviceId)
    {
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
        var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 32768;
        else if (context.Request.ContentLength is null or > 32768) return Results.StatusCode(413);
        GuiDiagnostic? report;
        try { report = await context.Request.ReadFromJsonAsync<GuiDiagnostic>(context.RequestAborted); }
        catch (JsonException) { return Results.BadRequest(); }
        if (report?.AppVersion is null || report.Schema <= 0 || report.Failures is not { Length: <= 100 } ||
            report.Failures.Any(x => x is null || x.Trace == Guid.Empty || x.MediaId <= 0 ||
                x.ElapsedMs < 0 || x.Status is < 0 or > 599)) return Results.BadRequest();

        if (report.Mirror is { } mirror)
        {
            if (mirror.Counts is not { Pending: >= 0 } || mirror.ConsecutiveFailures < 0 ||
                mirror.Catalog is { MissingAlbumLinks: < 0 } or { MissingTagLinks: < 0 }) return Results.BadRequest();
            if (mirror.LastFailure is { } failure && (!Enum.IsDefined(failure.Stage) || !Enum.IsDefined(failure.Issue) ||
                failure.Trace == Guid.Empty || failure.ElapsedMs < 0 || failure.HttpStatus is < 0 or > 599))
                return Results.BadRequest();
        }
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            var folder = Directory.CreateDirectory(directory);
            var now = DateTime.UtcNow;
            var prefix = $"{spaceId}-{deviceId}-";
            var total = 0;
            var count = 0;
            foreach (var file in folder.EnumerateFiles("*.json"))
            {
                if (file.LastWriteTimeUtc < now.AddDays(-7)) { file.Delete(); continue; }
                total++;
                if (file.Name.StartsWith(prefix, StringComparison.Ordinal)) count++;
            }
            if (count >= 20 || total >= 2000) return Results.StatusCode(429);
            var path = Path.Combine(directory, prefix + id + ".json");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(path, options);
            JsonSerializer.Serialize(stream, new { receivedUtc = now, report });
        }
        return Results.Json(id);
    }
}
