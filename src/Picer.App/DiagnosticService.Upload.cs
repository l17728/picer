using System.IO;
using System.Text.RegularExpressions;
using Picer.Core.Identity;

namespace Picer.App;

public sealed partial class DiagnosticService
{
    private static readonly Regex Failure = new(
        @"MediaRead trace=([0-9a-f]{32}); component=gui-thumbnail; mediaId=(\d+); stage=failed; elapsedMs=(\d+); [^\r\n]*?status=(\d*)",
        RegexOptions.NonBacktracking);

    public async Task<GuiDiagnostic> BuildUploadAsync(CancellationToken token)
    {
        var report = await BuildReportAsync(cancellationToken: token);
        var counts = report.Counts;
        var failures = new List<ThumbnailFailure>();
        var directory = Path.Combine(_dataRoot, "logs");
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "picer-*.log")
                         .OrderByDescending(File.GetLastWriteTimeUtc).Take(3))
            {
                var tail = await ReadTailAsync(file, 256 * 1024, token);
                foreach (var match in Failure.Matches(tail).Reverse())
                {
                    if (!long.TryParse(match.Groups[2].Value, out var id) || id <= 0 ||
                        !long.TryParse(match.Groups[3].Value, out var ms)) continue;
                    int.TryParse(match.Groups[4].Value, out var status);
                    failures.Add(new(Guid.ParseExact(match.Groups[1].Value, "N"), id, status, ms));
                    if (failures.Count == 100) break;
                }
                if (failures.Count == 100) break;
            }
        }
        return new(Version.Parse(report.AppVersion), report.DatabaseVersion, report.DatabaseIntegrity == "ok",
            counts["images"], counts["people"], counts["faces"], counts["videos"], counts["clipVectors"],
            counts["florenceResults"], counts["sceneDescriptions"], report.Components.Count(c => !c.Ready), failures.ToArray(), report.Mirror);
    }
}
