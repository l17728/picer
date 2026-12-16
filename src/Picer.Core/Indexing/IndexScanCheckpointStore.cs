using System.Text.Json;
using Picer.Core.Models;

namespace Picer.Core.Indexing;

public sealed record IndexScanSource(long Id, string Path, DateTime AddedUtc)
{
    public static IndexScanSource From(SourceFolder source) => new(source.Id, source.Path, source.AddedUtc);
}

/// <summary>Stores the remaining authorized local scan sources between GUI sessions.</summary>
public sealed class IndexScanCheckpointStore(string path)
{
    public IReadOnlyList<SourceFolder> Load(IReadOnlyList<SourceFolder> configured)
    {
        if (!File.Exists(path)) return [];
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var remaining = JsonSerializer.Deserialize<IndexScanSource[]>(input) ?? [];
        var authorized = configured.ToDictionary(source => IndexScanSource.From(source));
        return remaining.Distinct().Where(authorized.ContainsKey).Select(source => authorized[source]).ToArray();
    }

    public void Save(IEnumerable<SourceFolder> remaining)
    {
        var sources = remaining.Select(IndexScanSource.From).ToArray();
        if (sources.Length == 0)
        {
            Clear();
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, sources);
                output.Flush(flushToDisk: true);
            }
            File.Move(staged, path, overwrite: true);
        }
        finally { File.Delete(staged); }
    }

    public void Clear() => File.Delete(path);
}
